using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;

namespace Notif.Api.Endpoints;

/// <summary>
/// Service-to-service email endpoints used by app-svc for recruiter-composed mail, interview
/// invites and thread access. Not routed by the gateway. Caller presents <c>Authorization: Bearer &lt;NOTIF_INTERNAL_TOKEN&gt;</c>;
/// the comparison is constant-time and fails closed when the token is not configured.
/// </summary>
public static class InternalEmailEndpoint
{
    public const string TokenKey = "NOTIF_INTERNAL_TOKEN";
    public const int MaxIdempotencyKeyLength = 200;
    private const string BearerPrefix = "Bearer ";
    private const int MaxBodyLength = 200_000;
    private const int MaxIcsBytes = 256 * 1024;
    private const int MaxParticipants = 50;
    private const int MaxCcRecipients = 10;
    private const int MaxRevocations = 500;

    public static IEndpointRouteBuilder MapInternalEmailEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/internal/email", HandleAsync)
            .WithTags("Internal")
            .ExcludeFromDescription();
        app.MapPost("/api/internal/email/participants/revoke", RevokeAsync)
            .WithTags("Internal")
            .ExcludeFromDescription();
        return app;
    }

    public static async Task<IResult> HandleAsync(
        InternalEmailRequest request,
        HttpContext http,
        OutboundEmailQueue queue,
        IConfiguration config,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        if (Deny(http, config, loggerFactory) is { } denied)
            return denied;

        if (string.IsNullOrWhiteSpace(request.To)
            || string.IsNullOrWhiteSpace(request.Subject)
            || string.IsNullOrWhiteSpace(request.Html))
            return Invalid("email", "to, subject and html are required.");

        var to = EmailAddresses.ParseSingle(request.To);
        if (to is null)
            return Invalid("to", "to must be one email address.");

        if (request.Subject.Trim().Length > EmailOutboxMessage.SubjectMaxLength)
            return Invalid("subject", $"subject cannot exceed {EmailOutboxMessage.SubjectMaxLength} characters.");

        var html = EmailHtml.Sanitize(request.Html);
        if (!EmailHtml.HasText(html))
            return Invalid("html", "html must contain text.");

        if (html.Length > MaxBodyLength)
            return Invalid("html", $"html cannot exceed {MaxBodyLength} characters.");

        if (request.Text?.Length > MaxBodyLength)
            return Invalid("text", $"text cannot exceed {MaxBodyLength} characters.");

        if (request.IdempotencyKey?.Length > MaxIdempotencyKeyLength)
            return Invalid("idempotencyKey", $"idempotencyKey cannot exceed {MaxIdempotencyKeyLength} characters.");

        if (request.ApplicationId == Guid.Empty)
            return Invalid("applicationId", "applicationId cannot be the empty GUID.");

        if (request.Participants?.Count > MaxParticipants)
            return Invalid("participants", $"participants cannot exceed {MaxParticipants} addresses.");

        var participants = new List<string>();
        foreach (var value in request.Participants ?? [])
        {
            var address = EmailAddresses.ParseSingle(value);
            if (address is null)
                return Invalid("participants", "Every participant must be one email address.");
            participants.Add(address);
        }

        if (request.Cc?.Count > MaxCcRecipients)
            return Invalid("cc", $"cc cannot exceed {MaxCcRecipients} addresses.");
        var cc = new List<string>();
        foreach (var value in request.Cc ?? [])
        {
            var address = EmailAddresses.ParseSingle(value);
            if (address is null)
                return Invalid("cc", "Every cc entry must be one email address.");
            if (!address.Equals(to, StringComparison.OrdinalIgnoreCase)
                && !cc.Contains(address, StringComparer.OrdinalIgnoreCase))
                cc.Add(address);
        }

        EmailAttachment? attachment = null;
        if (!string.IsNullOrWhiteSpace(request.IcsContent))
        {
            var content = Encoding.UTF8.GetBytes(request.IcsContent);
            if (content.Length > MaxIcsBytes)
                return Invalid("icsContent", $"icsContent cannot exceed {MaxIcsBytes} bytes.");

            var fileName = Path.GetFileName(
                string.IsNullOrWhiteSpace(request.IcsFileName) ? "invite.ics" : request.IcsFileName);
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = "invite.ics";

            attachment = new EmailAttachment(fileName, "text/calendar", content);
        }

        var subject = request.Subject.Trim();
        var text = string.IsNullOrWhiteSpace(request.Text) ? StripTags(html) : request.Text;

        var queued = await queue.QueueAsync(
            new QueueEmailCommand(
                string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim(),
                to,
                subject,
                html,
                string.IsNullOrWhiteSpace(text) ? subject : text,
                attachment,
                request.ApplicationId,
                request.CompanyId,
                participants,
                cc),
            ct);

        return Results.Accepted(value: new { threadId = queued.ThreadId, queued = true });
    }

    /// <summary>
    /// Takes addresses off an application's thread. The thread's original recipient, the candidate,
    /// always stays.
    /// </summary>
    public static async Task<IResult> RevokeAsync(
        RevokeParticipantsRequest request,
        HttpContext http,
        NotifDbContext db,
        IConfiguration config,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        if (Deny(http, config, loggerFactory) is { } denied)
            return denied;

        if (request.ApplicationId is not { } applicationId || applicationId == Guid.Empty)
            return Invalid("applicationId", "applicationId is required.");

        if (request.Emails is null || request.Emails.Count > MaxRevocations)
            return Invalid("emails", $"emails is required and cannot exceed {MaxRevocations} addresses.");

        var addresses = new List<string>();
        foreach (var value in request.Emails)
        {
            var address = EmailAddresses.ParseSingle(value);
            if (address is null)
                return Invalid("emails", "Every entry must be one email address.");
            addresses.Add(address);
        }

        var threadId = await db.EmailThreads
            .Where(thread => thread.ApplicationId == applicationId)
            .Select(thread => (Guid?)thread.Id)
            .FirstOrDefaultAsync(ct);
        if (threadId is null)
            return Results.Ok(new { removed = 0 });

        // The send that opened the thread is its first outbound message.
        var candidate = await db.EmailMessages
            .Where(message => message.ThreadId == threadId && message.Direction == EmailDirection.Outbound)
            .OrderBy(message => message.CreatedAt)
            .Select(message => message.ToAddress.ToLower())
            .FirstOrDefaultAsync(ct);

        var removed = await db.EmailThreadParticipants
            .Where(participant => participant.ThreadId == threadId
                                  && participant.Address != candidate
                                  && addresses.Contains(participant.Address))
            .ExecuteDeleteAsync(ct);

        return Results.Ok(new { removed });
    }

    private static IResult? Deny(HttpContext http, IConfiguration config, ILoggerFactory loggerFactory)
    {
        var expected = config[TokenKey];
        if (string.IsNullOrWhiteSpace(expected))
        {
            loggerFactory.CreateLogger("InternalEmail")
                .LogError("{TokenKey} is not configured. Refusing the request.", TokenKey);
        }
        else if (IsAuthorized(http.Request.Headers.Authorization.ToString(), expected))
        {
            return null;
        }

        return Results.Json(new { message = "Unauthorized" }, statusCode: 401);
    }

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static bool IsAuthorized(string header, string expected)
    {
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var token = header[BearerPrefix.Length..].Trim();
        if (token.Length == 0)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(token)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    }

    /// <summary>Very small fallback for a caller that sends only HTML: the text part must still exist.</summary>
    private static string StripTags(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "))
            .Replace('\u00a0', ' ')
            .Trim();
}

public sealed record RevokeParticipantsRequest(Guid? ApplicationId, IReadOnlyList<string>? Emails);

/// <summary>Payload from app-svc. <see cref="IcsContent"/> is the raw VCALENDAR text, not base64.</summary>
public sealed record InternalEmailRequest(
    string To,
    string Subject,
    string Html,
    string? Text = null,
    string? IcsFileName = null,
    string? IcsContent = null,
    string? IdempotencyKey = null,
    Guid? ApplicationId = null,
    Guid? CompanyId = null,
    IReadOnlyList<string>? Participants = null,
    IReadOnlyList<string>? Cc = null);
