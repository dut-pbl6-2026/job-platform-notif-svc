using System.Net;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Net.Http.Headers;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;

namespace Notif.Api.Endpoints;

/// <summary>
/// Inbox for thread participants (MCP-NFR-05). There is deliberately no role that sees other people's
/// threads: an <c>Admin</c> is treated like any other caller.
/// </summary>
public static class EmailInboxEndpoint
{
    private const int MaxReplyLength = 200_000;

    public static IEndpointRouteBuilder MapEmailInboxEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/notifications/email").WithTags("EmailInbox");
        group.MapGet("/threads", ListThreads);
        group.MapGet("/threads/{threadId:guid}", GetThread);
        group.MapPost("/threads/{threadId:guid}/reply", Reply);
        group.MapGet("/threads/{threadId:guid}/attachments/{attachmentId:guid}", DownloadAttachment);
        return app;
    }

    private sealed record Caller(Guid UserId, string Email);

    private static async Task<(Caller? Caller, IResult? Denied)> ResolveCallerAsync(
        ClaimsPrincipal user, IUserEmailLookup lookup, CancellationToken ct)
    {
        var id = NotificationHistoryEndpoint.CallerId(user);
        if (id is null || !Guid.TryParse(id, out var userId))
            return (null, Results.Unauthorized());

        try
        {
            var email = await lookup.FindEmailAsync(userId, ct);
            return string.IsNullOrWhiteSpace(email)
                ? (null, Results.Unauthorized())
                : (new Caller(userId, email.Trim().ToLowerInvariant()), null);
        }
        catch (UserEmailLookupUnavailableException)
        {
            return (null, Results.Problem(
                "Email is temporarily unavailable: the caller's address could not be resolved.",
                statusCode: StatusCodes.Status503ServiceUnavailable));
        }
    }

    private static Task<bool> IsParticipantAsync(NotifDbContext db, Guid threadId, string email, CancellationToken ct) =>
        db.EmailThreadParticipants.AnyAsync(p => p.ThreadId == threadId && p.Address == email, ct);

    internal static async Task<IResult> ListThreads(
        HttpContext ctx,
        NotifDbContext db,
        IUserEmailLookup lookup,
        IConfiguration config,
        CancellationToken ct,
        int page = 1,
        int size = 20)
    {
        var (caller, denied) = await ResolveCallerAsync(ctx.User, lookup, ct);
        if (denied is not null)
            return denied;

        page = Math.Max(1, page);
        size = Math.Clamp(size, 1, 100);

        var email = caller!.Email;
        var role = ctx.User.FindFirst(ClaimTypes.Role)?.Value ?? ctx.User.FindFirst("role")?.Value;
        var isCandidate = string.Equals(role, "User", StringComparison.OrdinalIgnoreCase);
        var (sender, senderName) = SenderIdentity(config);
        var now = DateTime.UtcNow;
        var query = db.EmailThreads.AsNoTracking()
            .Where(thread => db.EmailThreadParticipants.Any(p => p.ThreadId == thread.Id && p.Address == email));

        var total = await query.CountAsync(ct);
        var rawItems = await query
            .OrderByDescending(thread => thread.LastMessageAt)
            .Skip((page - 1) * size)
            .Take(size)
            .Select(thread => new
            {
                thread.Id,
                thread.ApplicationId,
                thread.CompanyId,
                thread.Subject,
                thread.ReplyAlias,
                thread.LastMessageAt,
                messageCount = db.EmailMessages.Count(message => message.ThreadId == thread.Id),
                lastMessage = db.EmailMessages
                    .Where(message => message.ThreadId == thread.Id)
                    .OrderByDescending(message => message.SentAtUtc)
                    .Select(message => new
                    {
                        message.FromAddress,
                        message.ToAddress,
                        message.ToAddresses,
                        message.Body,
                        message.BodyExpiresAtUtc,
                        message.SentAtUtc,
                    })
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        var items = rawItems.Select(thread => new
        {
            thread.Id,
            thread.ApplicationId,
            thread.CompanyId,
            thread.Subject,
            thread.LastMessageAt,
            thread.messageCount,
            lastMessage = thread.lastMessage is null
                ? null
                : new
                {
                    FromAddress = MaskAddress(thread.lastMessage.FromAddress, email, thread.ReplyAlias, isCandidate),
                    FromName = FromNameFor(thread.lastMessage.FromAddress, isCandidate, sender, senderName),
                    ToAddress = MaskAddress(thread.lastMessage.ToAddress, email, thread.ReplyAlias, isCandidate),
                    ToAddresses = thread.lastMessage.ToAddresses
                        .Select(address => MaskAddress(address, email, thread.ReplyAlias, isCandidate))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    Body = thread.lastMessage.BodyExpiresAtUtc <= now ? "[redacted]" : thread.lastMessage.Body,
                    thread.lastMessage.SentAtUtc,
                },
        });

        return Results.Ok(new { items, total, page, size });
    }

    internal static async Task<IResult> GetThread(
        Guid threadId,
        HttpContext ctx,
        NotifDbContext db,
        IUserEmailLookup lookup,
        IConfiguration config,
        CancellationToken ct)
    {
        var (caller, denied) = await ResolveCallerAsync(ctx.User, lookup, ct);
        if (denied is not null)
            return denied;

        if (!await IsParticipantAsync(db, threadId, caller!.Email, ct))
            return Results.NotFound();

        var role = ctx.User.FindFirst(ClaimTypes.Role)?.Value ?? ctx.User.FindFirst("role")?.Value;
        var isCandidate = string.Equals(role, "User", StringComparison.OrdinalIgnoreCase);
        var (sender, senderName) = SenderIdentity(config);
        var now = DateTime.UtcNow;

        var thread = await db.EmailThreads.AsNoTracking()
            .FirstAsync(candidate => candidate.Id == threadId, ct);

        var rawMessages = await db.EmailMessages.AsNoTracking()
            .Where(message => message.ThreadId == threadId)
            .OrderBy(message => message.SentAtUtc)
            .Select(message => new
            {
                message.Id,
                Direction = message.Direction.ToString(),
                message.FromAddress,
                message.ToAddress,
                message.ToAddresses,
                message.CcAddresses,
                message.Subject,
                message.Body,
                message.BodyHtml,
                message.BodyExpiresAtUtc,
                message.SentAtUtc,
                attachments = message.Attachments.Select(attachment => new
                {
                    attachment.Id,
                    attachment.FileName,
                    attachment.ContentType,
                    attachment.SizeBytes,
                }),
            })
            .ToListAsync(ct);

        var messages = rawMessages.Select(message => new
        {
            message.Id,
            message.Direction,
            FromAddress = MaskAddress(message.FromAddress, caller.Email, thread.ReplyAlias, isCandidate),
            FromName = FromNameFor(message.FromAddress, isCandidate, sender, senderName),
            ToAddress = MaskAddress(message.ToAddress, caller.Email, thread.ReplyAlias, isCandidate),
            ToAddresses = message.ToAddresses
                .Select(address => MaskAddress(address, caller.Email, thread.ReplyAlias, isCandidate))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CcAddresses = (message.CcAddresses ?? [])
                .Select(address => MaskAddress(address, caller.Email, thread.ReplyAlias, isCandidate))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            message.Subject,
            Body = message.BodyExpiresAtUtc <= now ? "[redacted]" : message.Body,
            BodyHtml = message.BodyExpiresAtUtc <= now ? null : message.BodyHtml,
            message.SentAtUtc,
            message.attachments,
        });

        return Results.Ok(new
        {
            thread.Id,
            thread.ApplicationId,
            thread.CompanyId,
            thread.Subject,
            thread.ReplyAlias,
            messages,
        });
    }

    private static string MaskAddress(string address, string callerEmail, string replyAlias, bool isCandidate)
    {
        if (!isCandidate || string.Equals(address, callerEmail, StringComparison.OrdinalIgnoreCase))
            return address;
        return replyAlias;
    }

    /// <summary>The configured outbound mailbox (SMTP_FROM, which may include a display name) and its display name.</summary>
    private static (string? Address, string Name) SenderIdentity(IConfiguration config)
    {
        var address = EmailAddresses.ParseSingle(config[EmailSettings.SenderKey]);
        var name = config["SMTP_FROM_NAME"];
        return (address, string.IsNullOrWhiteSpace(name) ? "Vialo" : name.Trim());
    }

    /// <summary>
    /// App-sent mail comes from the shared SMTP mailbox. Recruiters should see the configured brand name
    /// instead of that mailbox address; candidates already get the reply alias and a friendly UI label.
    /// </summary>
    private static string? FromNameFor(string? address, bool isCandidate, string? senderAddress, string senderName) =>
        !isCandidate
        && senderAddress is not null
        && !string.IsNullOrWhiteSpace(address)
        && address.Equals(senderAddress, StringComparison.OrdinalIgnoreCase)
            ? senderName
            : null;

    internal static async Task<IResult> DownloadAttachment(
        Guid threadId,
        Guid attachmentId,
        HttpContext ctx,
        NotifDbContext db,
        IUserEmailLookup lookup,
        IEmailAttachmentStore store,
        CancellationToken ct)
    {
        var (caller, denied) = await ResolveCallerAsync(ctx.User, lookup, ct);
        if (denied is not null)
            return denied;

        if (!await IsParticipantAsync(db, threadId, caller!.Email, ct))
            return Results.NotFound();

        var now = DateTime.UtcNow;
        var attachment = await db.EmailAttachments.AsNoTracking()
            .FirstOrDefaultAsync(
                candidate => candidate.Id == attachmentId
                             && candidate.Message!.ThreadId == threadId
                             && candidate.Message.BodyExpiresAtUtc > now,
                ct);
        var content = attachment is null ? null : store.OpenRead(attachment.StorageKey);
        if (content is null)
            return Results.NotFound();

        // The type and name come from the sender: always download, never let the browser render it.
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.CacheControl = "private, no-store";
        var contentType = MediaTypeHeaderValue.TryParse(attachment!.ContentType, out var parsed)
                          && !parsed.MediaType.Value!.Contains('*')
            ? parsed.ToString()
            : "application/octet-stream";

        return Results.File(content, contentType, attachment.FileName);
    }

    internal static async Task<IResult> Reply(
        Guid threadId,
        ReplyEmailRequest request,
        HttpContext ctx,
        NotifDbContext db,
        IUserEmailLookup lookup,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            return Invalid("text", "Text is required.");
        if (request.Text.Length > MaxReplyLength)
            return Invalid("text", $"Text cannot exceed {MaxReplyLength} characters.");
        if (request.Html?.Length > MaxReplyLength)
            return Invalid("html", $"Html cannot exceed {MaxReplyLength} characters.");
        if (request.IdempotencyKey?.Length > InternalEmailEndpoint.MaxIdempotencyKeyLength)
            return Invalid(
                "idempotencyKey",
                $"idempotencyKey cannot exceed {InternalEmailEndpoint.MaxIdempotencyKeyLength} characters.");

        var (caller, denied) = await ResolveCallerAsync(ctx.User, lookup, ct);
        if (denied is not null)
            return denied;

        if (!await IsParticipantAsync(db, threadId, caller!.Email, ct))
            return Results.NotFound();

        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? null
            : OutboundEmailQueue.Hash($"{caller.UserId:N}|{request.IdempotencyKey.Trim()}");
        if (key is not null && await FindReplyAsync(db, threadId, key, ct) is { } earlier)
            return earlier;

        var thread = await db.EmailThreads.FirstAsync(candidate => candidate.Id == threadId, ct);
        var addresses = await db.EmailThreadParticipants
            .Where(participant => participant.ThreadId == threadId)
            .Select(participant => participant.Address)
            .ToListAsync(ct);

        var recipients = EmailParticipantPolicy.Recipients(addresses, caller.Email, thread.ReplyAlias);
        if (recipients.Count == 0)
            return Results.Conflict(new { message = "The thread has no other participant to reply to." });

        var parent = await db.EmailMessages.AsNoTracking()
            .Where(message => message.ThreadId == threadId)
            .OrderByDescending(message => message.SentAtUtc)
            .Select(message => new { message.MessageId, message.References })
            .FirstOrDefaultAsync(ct);

        var text = request.Text.Trim();
        var html = EmailHtml.Sanitize(request.Html);
        if (html.Length > MaxReplyLength)
            return Invalid("html", $"Html cannot exceed {MaxReplyLength} characters.");
        if (!EmailHtml.HasText(html))
            html = $"<p>{WebUtility.HtmlEncode(text).ReplaceLineEndings("<br>")}</p>";
        var headers = new EmailHeaders(
            thread.ReplyAlias,
            MessageIds.Create(thread.ReplyAlias[(thread.ReplyAlias.LastIndexOf('@') + 1)..]),
            parent?.MessageId,
            parent is null ? null : MessageIds.Chain(parent.References, parent.MessageId));
        var now = DateTime.UtcNow;

        var outbound = new EmailMessage(
            threadId,
            EmailDirection.Outbound,
            headers.MessageId!,
            caller.Email,
            recipients[0],
            EmailParticipantPolicy.ReplySubject(thread.Subject),
            text,
            now,
            headers.InReplyTo,
            headers.References,
            otherToAddresses: recipients.Skip(1),
            idempotencyKey: key,
            bodyHtml: html);

        db.EmailMessages.Add(outbound);
        thread.RecordMessage(now);

        foreach (var recipient in recipients)
        {
            db.EmailOutboxMessages.Add(new EmailOutboxMessage(
                $"reply:{outbound.Id:N}:{OutboundEmailQueue.Hash(recipient)}",
                recipient,
                outbound.Subject,
                html,
                text,
                now,
                threadId: threadId,
                headers: headers));
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (key is not null && ex.IsUniqueViolation())
        {
            db.ChangeTracker.Clear();
            return await FindReplyAsync(db, threadId, key, ct)
                   ?? throw new InvalidOperationException("The reply conflicted but was not found.", ex);
        }

        return Accepted(recipients.Count, outbound.Id);
    }

    private static async Task<IResult?> FindReplyAsync(
        NotifDbContext db, Guid threadId, string key, CancellationToken ct)
    {
        var message = await db.EmailMessages.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ThreadId == threadId && m.IdempotencyKey == key, ct);
        return message is null ? null : Accepted(message.ToAddresses.Length, message.Id);
    }

    private static IResult Accepted(int queued, Guid messageId) =>
        Results.Accepted(value: new { queued, messageId });

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
}

public sealed record ReplyEmailRequest(string? Text, string? IdempotencyKey = null, string? Html = null);
