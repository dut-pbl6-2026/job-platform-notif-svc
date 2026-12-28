namespace Notif.Core.Interfaces;

/// <summary>One file attached to an outgoing message. Content is already encoded bytes.</summary>
public sealed record EmailAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>Threading headers of an outgoing message. Null values are left to the transport.</summary>
public sealed record EmailHeaders(string? ReplyTo, string? MessageId, string? InReplyTo, string? References);

public sealed record OutgoingEmail(
    string To,
    string Subject,
    string HtmlBody,
    string TextBody,
    EmailAttachment? Attachment = null,
    EmailHeaders? Headers = null,
    IReadOnlyList<string>? Cc = null);

/// <summary>Sends a rendered notification email through the configured transport.</summary>
public interface INotificationService
{
    Task SendAsync(string to, string subject, string htmlBody, string textBody, CancellationToken ct = default);

    /// <summary>
    /// Attachment-aware send. Transports that cannot attach fall back to the plain body, so an internal
    /// caller that sends a calendar file still delivers the invitation text.
    /// </summary>
    Task SendAsync(
        string to,
        string subject,
        string htmlBody,
        string textBody,
        EmailAttachment? attachment,
        CancellationToken ct = default)
        => SendAsync(to, subject, htmlBody, textBody, ct);

    Task SendAsync(OutgoingEmail email, CancellationToken ct = default) =>
        SendAsync(email.To, email.Subject, email.HtmlBody, email.TextBody, email.Attachment, ct);
}
