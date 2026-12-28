using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;

namespace Notif.Infrastructure.Services;

/// <param name="To">A bare address, as returned by <see cref="EmailAddresses"/>.</param>
/// <param name="Participants">Bare addresses that join the thread but are not sent this message.</param>
/// <param name="Cc">Bare addresses that receive a copy (Cc) and join the thread.</param>
public sealed record QueueEmailCommand(
    string? IdempotencyKey,
    string To,
    string Subject,
    string Html,
    string Text,
    EmailAttachment? Attachment,
    Guid? ApplicationId,
    Guid? CompanyId,
    IReadOnlyList<string> Participants,
    IReadOnlyList<string>? Cc = null);

public sealed record QueuedEmail(Guid? ThreadId);

/// <summary>
/// Writes a send request to the durable outbox and, for an application, to its email thread.
/// Everything is committed in one transaction, once per idempotency key.
/// </summary>
public sealed class OutboundEmailQueue(
    NotifDbContext db,
    IEmailAttachmentStore attachments,
    IConfiguration config,
    ILogger<OutboundEmailQueue> logger)
{
    private const int MaxWriteAttempts = 5;

    public async Task<QueuedEmail> QueueAsync(QueueEmailCommand command, CancellationToken ct)
    {
        var key = "internal:" + Hash(command.IdempotencyKey ?? Guid.NewGuid().ToString("N"));

        for (var attempt = 1; ; attempt++)
        {
            var queued = await db.EmailOutboxMessages.AsNoTracking()
                .Where(message => message.IdempotencyKey == key)
                .Select(message => new QueuedEmail(message.ThreadId))
                .FirstOrDefaultAsync(ct);
            if (queued is not null)
                return queued;

            var storedFiles = new List<string>();
            try
            {
                return await WriteAsync(command, key, storedFiles, ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation() && attempt < MaxWriteAttempts)
            {
                // A concurrent request created the thread, a participant or this very send; start over.
                db.ChangeTracker.Clear();
                Discard(storedFiles);
            }
            catch
            {
                Discard(storedFiles);
                throw;
            }
        }
    }

    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private async Task<QueuedEmail> WriteAsync(
        QueueEmailCommand command,
        string key,
        List<string> storedFiles,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        EmailThread? thread = null;
        EmailHeaders? headers = null;

        if (command.ApplicationId is { } applicationId)
        {
            var replyDomain = config[EmailSettings.ReplyDomainKey]?.Trim().Trim('.');
            thread = await db.EmailThreads.FirstOrDefaultAsync(t => t.ApplicationId == applicationId, ct);

            if (thread is null && string.IsNullOrWhiteSpace(replyDomain))
            {
                logger.LogError(
                    "{Setting} is not configured: the email for application {ApplicationId} is sent without a thread.",
                    EmailSettings.ReplyDomainKey, applicationId);
            }
            else
            {
                if (thread is null)
                {
                    thread = EmailThread.ForApplication(applicationId, command.CompanyId, command.Subject, replyDomain!);
                    db.EmailThreads.Add(thread);
                }

                headers = await RecordAsync(thread, command, replyDomain, now, storedFiles, ct);
            }
        }

        db.EmailOutboxMessages.Add(new EmailOutboxMessage(
            key,
            command.To,
            command.Subject,
            command.Html,
            command.Text,
            now,
            command.Attachment?.FileName,
            command.Attachment?.ContentType,
            command.Attachment?.Content,
            thread?.Id,
            headers,
            command.Cc));

        await db.SaveChangesAsync(ct);
        return new QueuedEmail(thread?.Id);
    }

    private async Task<EmailHeaders> RecordAsync(
        EmailThread thread,
        QueueEmailCommand command,
        string? replyDomain,
        DateTime now,
        List<string> storedFiles,
        CancellationToken ct)
    {
        var sender = EmailAddresses.ParseSingle(config[EmailSettings.SenderKey]);

        var known = await db.EmailThreadParticipants
            .Where(participant => participant.ThreadId == thread.Id)
            .Select(participant => participant.Address)
            .ToListAsync(ct);

        var joining = command.Participants
            .Concat(command.Cc ?? [])
            .Prepend(command.To)
            .Distinct(StringComparer.Ordinal)
            .Except(known, StringComparer.Ordinal)
            .Where(address => address != sender && !EmailAddresses.IsOnDomain(address, replyDomain));
        foreach (var address in joining)
            db.EmailThreadParticipants.Add(new EmailThreadParticipant(thread.Id, address));

        var previous = await db.EmailMessages.AsNoTracking()
            .Where(message => message.ThreadId == thread.Id)
            .OrderByDescending(message => message.SentAtUtc)
            .Select(message => new { message.MessageId, message.References })
            .FirstOrDefaultAsync(ct);

        var aliasDomain = thread.ReplyAlias[(thread.ReplyAlias.LastIndexOf('@') + 1)..];
        var headers = new EmailHeaders(
            thread.ReplyAlias,
            MessageIds.Create(aliasDomain),
            previous?.MessageId,
            previous is null ? null : MessageIds.Chain(previous.References, previous.MessageId));

        var message = new EmailMessage(
            thread.Id,
            EmailDirection.Outbound,
            headers.MessageId!,
            sender ?? thread.ReplyAlias,
            command.To,
            command.Subject,
            command.Text,
            now,
            headers.InReplyTo,
            headers.References,
            bodyHtml: command.Html,
            ccAddresses: command.Cc);
        db.EmailMessages.Add(message);
        thread.AssignCompany(command.CompanyId);
        thread.RecordMessage(now);

        if (command.Attachment is { } file)
        {
            var (storageKey, size) = await attachments.SaveAsync(
                message.Id, file.FileName, file.ContentType, file.Content, ct);
            storedFiles.Add(storageKey);
            db.EmailAttachments.Add(new StoredEmailAttachment(
                message.Id, file.FileName, file.ContentType, size, storageKey));
        }

        return headers;
    }

    private void Discard(IEnumerable<string> storageKeys)
    {
        foreach (var storageKey in storageKeys)
        {
            try
            {
                attachments.Delete(storageKey);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not remove the unreferenced attachment {StorageKey}.", storageKey);
            }
        }
    }
}
