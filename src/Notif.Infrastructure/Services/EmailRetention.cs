using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Notif.Core.Email;
using Notif.Infrastructure.Data;

namespace Notif.Infrastructure.Services;

public sealed record EmailRetentionResult(int Messages, int Attachments, int OutboxMessages);

/// <summary>EMAIL-05: after one year, bodies are redacted and attachment files are removed.</summary>
public sealed class EmailRetention(
    NotifDbContext db,
    IEmailAttachmentStore attachments,
    ILogger<EmailRetention> logger)
{
    private const int BatchSize = 200;

    public async Task<EmailRetentionResult> RunAsync(DateTime nowUtc, CancellationToken ct) => new(
        await RedactMessagesAsync(nowUtc, ct),
        await DeleteAttachmentsAsync(nowUtc, ct),
        await RedactOutboxAsync(nowUtc, ct));

    private async Task<int> RedactMessagesAsync(DateTime nowUtc, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var expired = await db.EmailMessages
                .Where(message => message.BodyRedactedAtUtc == null && message.BodyExpiresAtUtc <= nowUtc)
                .OrderBy(message => message.BodyExpiresAtUtc)
                .Take(BatchSize)
                .ToListAsync(ct);
            foreach (var message in expired)
                message.RedactBody();

            await db.SaveChangesAsync(ct);
            total += expired.Count;
            if (expired.Count < BatchSize)
                return total;
        }
    }

    private async Task<int> DeleteAttachmentsAsync(DateTime nowUtc, CancellationToken ct)
    {
        var total = 0;
        var failed = new List<Guid>();
        while (true)
        {
            var expired = await db.EmailAttachments
                .Where(attachment => attachment.Message!.BodyExpiresAtUtc <= nowUtc && !failed.Contains(attachment.Id))
                .OrderBy(attachment => attachment.CreatedAt)
                .Take(BatchSize)
                .ToListAsync(ct);

            foreach (var attachment in expired)
            {
                try
                {
                    attachments.Delete(attachment.StorageKey);
                    db.EmailAttachments.Remove(attachment);
                    total++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The row stays so the next pass tries the file again.
                    failed.Add(attachment.Id);
                    logger.LogError(ex, "Could not delete expired attachment {AttachmentId}.", attachment.Id);
                }
            }

            await db.SaveChangesAsync(ct);
            if (expired.Count < BatchSize)
                return total;
        }
    }

    private async Task<int> RedactOutboxAsync(DateTime nowUtc, CancellationToken ct)
    {
        var cutoff = nowUtc - EmailRetentionPolicy.BodyRetention;
        var total = 0;
        while (true)
        {
            var expired = await db.EmailOutboxMessages
                .Where(message => message.BodyRedactedAtUtc == null && message.CreatedAt <= cutoff)
                .OrderBy(message => message.CreatedAt)
                .Take(BatchSize)
                .ToListAsync(ct);
            foreach (var message in expired)
                message.Redact(nowUtc);

            await db.SaveChangesAsync(ct);
            total += expired.Count;
            if (expired.Count < BatchSize)
                return total;
        }
    }
}
