using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Infrastructure.Configuration;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;

namespace Notif.Api.Endpoints;

/// <summary>
/// Signed provider webhook (EMAIL-02..04). Mail joins a thread only when its sender already takes part in it.
/// Every accepted delivery gets the same answer, so the caller cannot learn whether mail was kept or dropped.
/// </summary>
public static class InboundEmailEndpoint
{
    private const int MaxAttachmentBytes = 10 * 1024 * 1024;
    // 10 MB attachments expand ~33% in base64; cap raw body before allocating MemoryStream.
    private const int MaxRawBodyBytes = 15 * 1024 * 1024;

    public static IEndpointRouteBuilder MapInboundEmailEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/internal/email/inbound", HandleAsync)
            .WithTags("Internal")
            .ExcludeFromDescription();
        return app;
    }

    public static async Task<IResult> HandleAsync(
        HttpContext http,
        NotifDbContext db,
        IEmailAttachmentStore attachments,
        IConfiguration config,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("InboundEmail");
        var secret = SecretValue.Usable(config[EmailSettings.InboundSecretKey]);

        if (secret is null)
        {
            logger.LogError("{SecretKey} is not configured. Refusing inbound mail.", EmailSettings.InboundSecretKey);
            return Results.Problem("Inbound email is not configured.", statusCode: 503);
        }

        // Validate header presence and timestamp replay window before buffering the body into RAM.
        var providedSignature = http.Request.Headers[InboundEmailSecurity.SignatureHeader].ToString();
        var providedTimestamp = http.Request.Headers[InboundEmailSecurity.TimestampHeader].ToString();
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(providedSignature)
            || !long.TryParse(providedTimestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs(now.ToUnixTimeSeconds() - seconds) > (long)InboundEmailSecurity.ReplayWindow.TotalSeconds)
            return Results.Json(new { message = "Unauthorized" }, statusCode: 401);

        if (http.Request.ContentLength is > MaxRawBodyBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var raw = await ReadBoundedAsync(http.Request.Body, MaxRawBodyBytes, ct);
        if (raw is null)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        if (!InboundEmailSecurity.VerifySignature(
                providedSignature,
                providedTimestamp,
                secret,
                raw,
                now))
            return Results.Json(new { message = "Unauthorized" }, statusCode: 401);

        InboundEmailRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<InboundEmailRequest>(
                raw, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { message = "Invalid JSON payload." });
        }

        if (request is null)
            return Results.BadRequest(new { message = "Invalid JSON payload." });

        var providerId = First(request.ProviderMessageId, request.MessageId);
        var messageId = MessageIds.Normalize(First(request.MessageId, request.ProviderMessageId));
        var from = EmailAddresses.ParseSingle(request.From);
        var to = EmailAddresses.ParseList(request.To);

        if (providerId is null || messageId is null || from is null || to.Count == 0
            || string.IsNullOrWhiteSpace(request.Text))
            return Results.BadRequest(new
            {
                message = "providerMessageId or messageId, one from address, to and text are required.",
            });

        if (providerId.Length > InboundEmailReceipt.ProviderMessageIdMaxLength
            || messageId.Length > EmailMessage.MessageIdMaxLength)
            return Results.BadRequest(new { message = "Message identifiers are too long." });

        var files = new List<(string FileName, string ContentType, byte[] Content)>();
        var totalBytes = 0;
        foreach (var attachment in request.Attachments ?? [])
        {
            if (string.IsNullOrWhiteSpace(attachment.FileName)
                || string.IsNullOrWhiteSpace(attachment.ContentType)
                || string.IsNullOrWhiteSpace(attachment.ContentBase64))
                continue;

            byte[] content;
            try
            {
                content = Convert.FromBase64String(attachment.ContentBase64);
            }
            catch (FormatException)
            {
                return Results.BadRequest(new { message = "Attachment content must be base64." });
            }

            totalBytes += content.Length;
            if (totalBytes > MaxAttachmentBytes)
                return Results.BadRequest(new { message = "Attachments exceed the 10 MB limit." });

            if (content.Length > 0)
                files.Add((
                    Truncate(FileName(attachment.FileName), StoredEmailAttachment.FileNameMaxLength),
                    Truncate(attachment.ContentType.Trim(), StoredEmailAttachment.ContentTypeMaxLength),
                    content));
        }

        if (await db.InboundEmailReceipts.AnyAsync(receipt => receipt.ProviderMessageId == providerId, ct))
            return Duplicate();

        var receivedAt = ToUtc(request.ReceivedAtUtc);
        var stored = new List<string>();

        try
        {
            if (await db.EmailMessages.AnyAsync(
                    message => message.MessageId == messageId || message.ProviderMessageId == providerId, ct))
            {
                db.InboundEmailReceipts.Add(new InboundEmailReceipt(providerId, null, receivedAt));
                await db.SaveChangesAsync(ct);
                return Duplicate();
            }

            var thread = await FindThreadAsync(db, request, to, from, config[EmailSettings.ReplyDomainKey], ct);
            if (thread is null)
            {
                logger.LogWarning("Inbound email {ProviderId} was not added to any thread.", providerId);
            }
            else
            {
                var message = new EmailMessage(
                    thread.Id,
                    EmailDirection.Inbound,
                    messageId,
                    from,
                    to[0],
                    Truncate(
                        string.IsNullOrWhiteSpace(request.Subject) ? "(no subject)" : request.Subject.Trim(),
                        EmailMessage.SubjectMaxLength),
                    request.Text,
                    receivedAt,
                    MessageIds.Normalize(request.InReplyTo),
                    MessageIds.Join(MessageIds.Split(request.References)),
                    providerId,
                    otherToAddresses: to.Skip(1));
                db.EmailMessages.Add(message);
                thread.RecordMessage(receivedAt);

                foreach (var file in files)
                {
                    var (storageKey, size) = await attachments.SaveAsync(
                        message.Id, file.FileName, file.ContentType, file.Content, ct);
                    stored.Add(storageKey);
                    db.EmailAttachments.Add(new StoredEmailAttachment(
                        message.Id, file.FileName, file.ContentType, size, storageKey));
                }
            }

            db.InboundEmailReceipts.Add(new InboundEmailReceipt(providerId, thread?.Id, receivedAt));
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same delivery arrived twice at once and the other request stored it.
            Discard(attachments, stored);
            return Duplicate();
        }
        catch
        {
            Discard(attachments, stored);
            throw;
        }

        return Results.Accepted(value: new { received = true });
    }

    private static async Task<EmailThread?> FindThreadAsync(
        NotifDbContext db,
        InboundEmailRequest request,
        IReadOnlyList<string> to,
        string from,
        string? replyDomain,
        CancellationToken ct)
    {
        var aliasThreadId = to
            .Select(address => ReplyAlias.Parse(address, replyDomain ?? ""))
            .FirstOrDefault(id => id is not null);

        if (aliasThreadId is not null
            && await db.EmailThreads.FirstOrDefaultAsync(thread => thread.Id == aliasThreadId, ct) is { } aliased)
        {
            var participant = await db.EmailThreadParticipants
                .AnyAsync(p => p.ThreadId == aliased.Id && p.Address == from, ct);
            return participant ? aliased : null;
        }

        var references = MessageIds.Split(request.References)
            .Append(MessageIds.Normalize(request.InReplyTo))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (references.Length == 0)
            return null;

        return await db.EmailThreads
            .Where(thread =>
                db.EmailMessages.Any(m => m.ThreadId == thread.Id && references.Contains(m.MessageId))
                && db.EmailThreadParticipants.Any(p => p.ThreadId == thread.Id && p.Address == from))
            .FirstOrDefaultAsync(ct);
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var read = await body.ReadAsync(chunk, ct);
            if (read == 0)
                return buffer.ToArray();

            total += read;
            if (total > maxBytes)
                return null;

            buffer.Write(chunk, 0, read);
        }
    }

    private static string FileName(string value) =>
        Path.GetFileName(value.Trim()) is { Length: > 0 } name ? name : "attachment";

    private static IResult Duplicate() => Results.Ok(new { received = true, duplicate = true });

    private static void Discard(IEmailAttachmentStore attachments, IEnumerable<string> storageKeys)
    {
        foreach (var storageKey in storageKeys)
            attachments.Delete(storageKey);
    }

    // A time without an offset is taken as UTC, as the field name promises. A future time would
    // postpone redaction, so it is clamped to now.
    private static DateTime ToUtc(DateTime? value)
    {
        var now = DateTime.UtcNow;
        if (value is not { } time)
            return now;

        var utc = time.Kind == DateTimeKind.Local
            ? time.ToUniversalTime()
            : DateTime.SpecifyKind(time, DateTimeKind.Utc);
        return utc > now ? now : utc;
    }

    private static string? First(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim()
        : !string.IsNullOrWhiteSpace(second) ? second.Trim()
        : null;

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}

public sealed record InboundEmailAttachment(string? FileName, string? ContentType, string? ContentBase64);

public sealed record InboundEmailRequest(
    string? ProviderMessageId,
    string? MessageId,
    string? From,
    string? To,
    string? Subject,
    string? Text,
    string? InReplyTo,
    string? References,
    DateTime? ReceivedAtUtc,
    IReadOnlyList<InboundEmailAttachment>? Attachments);
