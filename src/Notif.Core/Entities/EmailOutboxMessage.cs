using Notif.Core.Email;
using Notif.Core.Interfaces;
using SharedKernel;

namespace Notif.Core.Entities;

public enum EmailOutboxStatus
{
    Pending,
    Sent,
    Failed,
}

public class EmailOutboxMessage : Entity
{
    public const int IdempotencyKeyMaxLength = 128;
    public const int AddressMaxLength = 320;
    public const int SubjectMaxLength = 256;
    public const int LastErrorMaxLength = 2000;
    public const int AttachmentFileNameMaxLength = 255;
    public const int AttachmentContentTypeMaxLength = 100;
    public const string RedactedBody = "[redacted]";

    public string IdempotencyKey { get; private set; } = "";
    public string ToAddress { get; private set; } = "";
    /// <summary>Carbon-copy recipients sent in the Cc header; null/empty when there were none.</summary>
    public string[]? CcAddresses { get; private set; }
    public string Subject { get; private set; } = "";
    public string HtmlBody { get; private set; } = "";
    public string TextBody { get; private set; } = "";
    public string? AttachmentFileName { get; private set; }
    public string? AttachmentContentType { get; private set; }
    public byte[]? AttachmentContent { get; private set; }
    public EmailOutboxStatus Status { get; private set; } = EmailOutboxStatus.Pending;
    public int Attempts { get; private set; }
    public DateTime NextAttemptAtUtc { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? SentAtUtc { get; private set; }
    public Guid ConcurrencyStamp { get; private set; } = Guid.NewGuid();
    public Guid? ThreadId { get; private set; }
    public string? ReplyTo { get; private set; }
    public string? MessageId { get; private set; }
    public string? InReplyTo { get; private set; }
    public string? References { get; private set; }
    public DateTime? BodyRedactedAtUtc { get; private set; }

    private EmailOutboxMessage() { }

    public EmailOutboxMessage(
        string idempotencyKey,
        string toAddress,
        string subject,
        string htmlBody,
        string textBody,
        DateTime nowUtc,
        string? attachmentFileName = null,
        string? attachmentContentType = null,
        byte[]? attachmentContent = null,
        Guid? threadId = null,
        EmailHeaders? headers = null,
        IEnumerable<string>? ccAddresses = null)
    {
        IdempotencyKey = Normalize(idempotencyKey, IdempotencyKeyMaxLength, nameof(idempotencyKey));
        ToAddress = Normalize(toAddress, AddressMaxLength, nameof(toAddress));
        Subject = Normalize(subject, SubjectMaxLength, nameof(subject));
        HtmlBody = Normalize(htmlBody, int.MaxValue, nameof(htmlBody));
        TextBody = Normalize(textBody, int.MaxValue, nameof(textBody));
        AttachmentFileName = Trim(attachmentFileName, AttachmentFileNameMaxLength);
        AttachmentContentType = Trim(attachmentContentType, AttachmentContentTypeMaxLength);
        AttachmentContent = attachmentContent;
        NextAttemptAtUtc = nowUtc;
        ThreadId = threadId;
        ReplyTo = Trim(headers?.ReplyTo, AddressMaxLength);
        MessageId = Trim(headers?.MessageId, EmailMessage.MessageIdMaxLength);
        InReplyTo = Trim(headers?.InReplyTo, EmailMessage.MessageIdMaxLength);
        References = Trim(headers?.References, EmailMessage.ReferencesMaxLength);
        var cc = (ccAddresses ?? [])
            .Select(address => address?.Trim() ?? "")
            .Where(address => address.Length > 0)
            .Select(address => Normalize(address, AddressMaxLength, nameof(ccAddresses)))
            .Where(address => !address.Equals(ToAddress, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        CcAddresses = cc.Length > 0 ? cc : null;

        if ((AttachmentFileName is null) != (AttachmentContent is null))
            throw new ArgumentException("Attachment file name and content must be provided together.");
        if (AttachmentContent is not null && AttachmentContentType is null)
            throw new ArgumentException("Attachment content type is required.", nameof(attachmentContentType));
    }

    public OutgoingEmail ToOutgoingEmail() => new(
        ToAddress,
        Subject,
        HtmlBody,
        TextBody,
        AttachmentFileName is not null && AttachmentContentType is not null && AttachmentContent is not null
            ? new EmailAttachment(AttachmentFileName, AttachmentContentType, AttachmentContent)
            : null,
        new EmailHeaders(ReplyTo, MessageId, InReplyTo, References),
        CcAddresses);

    public void Redact(DateTime nowUtc)
    {
        if (BodyRedactedAtUtc is not null)
            return;

        HtmlBody = RedactedBody;
        TextBody = RedactedBody;
        AttachmentFileName = null;
        AttachmentContentType = null;
        AttachmentContent = null;
        BodyRedactedAtUtc = nowUtc;
        if (Status == EmailOutboxStatus.Pending)
        {
            Status = EmailOutboxStatus.Failed;
            LastError = "Expired before it could be delivered.";
        }

        ConcurrencyStamp = Guid.NewGuid();
        Touch();
    }

    public bool CanAttempt(DateTime nowUtc) =>
        Status == EmailOutboxStatus.Pending && NextAttemptAtUtc <= nowUtc;

    public void Lease(DateTime nowUtc)
    {
        NextAttemptAtUtc = nowUtc.AddMinutes(10);
        ConcurrencyStamp = Guid.NewGuid();
        Touch();
    }

    public void MarkSent(DateTime nowUtc)
    {
        Status = EmailOutboxStatus.Sent;
        SentAtUtc = nowUtc;
        LastError = null;
        ConcurrencyStamp = Guid.NewGuid();
        Touch();
    }

    public void RecordFailure(string error, DateTime nowUtc)
    {
        Attempts++;
        LastError = error.Length > LastErrorMaxLength ? error[..LastErrorMaxLength] : error;

        if (EmailOutboxPolicy.ShouldGiveUp(Attempts))
        {
            Status = EmailOutboxStatus.Failed;
        }
        else
        {
            var next = EmailOutboxPolicy.NextAttemptAt(Attempts, nowUtc);
            NextAttemptAtUtc = next ?? nowUtc;
        }

        ConcurrencyStamp = Guid.NewGuid();
        Touch();
    }

    private static string Normalize(string value, int maxLength, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            throw new ArgumentException($"Value cannot exceed {maxLength} characters.", parameter);
        return trimmed;
    }

    private static string? Trim(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
