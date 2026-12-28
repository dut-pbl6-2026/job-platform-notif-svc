using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;
using Notif.Core.Email;
using Notif.Core.Interfaces;

namespace Notif.Infrastructure.Services;

/// <summary>SMTP email sender (MailHog locally, STARTTLS/prod otherwise).</summary>
public class SmtpEmailSender : INotificationService
{
    private readonly IConfiguration _config;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(IConfiguration config, ILogger<SmtpEmailSender> logger)
    {
        _config = config;
        _logger = logger;
    }

    public Task SendAsync(string to, string subject, string htmlBody, string textBody, CancellationToken ct = default) =>
        SendAsync(to, subject, htmlBody, textBody, attachment: null, ct);

    public Task SendAsync(
        string to,
        string subject,
        string htmlBody,
        string textBody,
        EmailAttachment? attachment,
        CancellationToken ct = default) =>
        SendAsync(new OutgoingEmail(to, subject, htmlBody, textBody, attachment), ct);

    public async Task SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(email.To);
        var host = _config["SMTP_HOST"] ?? "";
        var portStr = _config["SMTP_PORT"] ?? "587";
        var user = _config["SMTP_USER"];
        var pass = _config["SMTP_PASS"];
        var from = _config["SMTP_FROM"] ?? "noreply@job-platform.local";
        if (!int.TryParse(portStr, out var port))
        {
            port = 587;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            throw new InvalidOperationException("SMTP not configured. Set SMTP_HOST.");
        }

        var fromName = _config["SMTP_FROM_NAME"];
        if (string.IsNullOrWhiteSpace(fromName))
            fromName = "Vialo";

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(fromName, MailboxAddress.Parse(from).Address));
        message.To.Add(MailboxAddress.Parse(email.To.Trim()));
        foreach (var cc in email.Cc ?? [])
        {
            if (cc.Equals(email.To.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            message.Cc.Add(MailboxAddress.Parse(cc.Trim()));
        }
        message.Subject = email.Subject;
        ApplyHeaders(message, email.Headers);

        var builder = new BodyBuilder { HtmlBody = email.HtmlBody, TextBody = email.TextBody };
        if (email.Attachment is { } attachment)
        {
            builder.Attachments.Add(
                attachment.FileName,
                attachment.Content,
                ContentType.Parse(attachment.ContentType));
        }

        message.Body = builder.ToMessageBody();

        using var client = new SmtpClient();
        var secure = SecureSocketOptions.StartTls;
        if (host is "localhost" or "127.0.0.1" or "mailhog")
        {
            secure = SecureSocketOptions.None;
        }

        await client.ConnectAsync(host, port, secure, ct);
        if (!string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(pass))
        {
            await client.AuthenticateAsync(user, pass, ct);
        }

        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
        _logger.LogInformation(
            "Email sent to {Recipient} subject {Subject} attachment {Attachment}.",
            email.To,
            email.Subject,
            email.Attachment?.FileName ?? "none");
    }

    private static void ApplyHeaders(MimeMessage message, EmailHeaders? headers)
    {
        if (headers is null)
            return;

        if (!string.IsNullOrWhiteSpace(headers.ReplyTo))
            message.ReplyTo.Add(MailboxAddress.Parse(headers.ReplyTo));

        if (BareId(headers.MessageId) is { } messageId)
            message.MessageId = messageId;

        if (BareId(headers.InReplyTo) is { } inReplyTo)
            message.InReplyTo = inReplyTo;

        foreach (var reference in MessageIds.Split(headers.References).Select(BareId).OfType<string>())
            message.References.Add(reference);
    }

    // Ids copied from inbound mail can be malformed; MimeKit throws on those, which would block the send.
    private static string? BareId(string? value)
    {
        var id = value?.Trim().Trim('<', '>');
        return !string.IsNullOrEmpty(id) && MimeUtils.ParseMessageId(id) == id ? id : null;
    }
}
