using Notif.Core.Email;
using SharedKernel;

namespace Notif.Core.Entities;

public enum EmailDirection
{
    Inbound,
    Outbound,
}

public class EmailMessage : Entity
{
    public const int MessageIdMaxLength = 256;
    public const int AddressMaxLength = 320;
    public const int SubjectMaxLength = 256;
    public const int ReferencesMaxLength = 2000;
    public const int IdempotencyKeyMaxLength = 64;

    public Guid ThreadId { get; private set; }
    public EmailThread? Thread { get; private set; }
    public EmailDirection Direction { get; private set; }
    public string MessageId { get; private set; } = "";
    public string? InReplyTo { get; private set; }
    public string? References { get; private set; }
    public string FromAddress { get; private set; } = "";
    public string ToAddress { get; private set; } = "";
    public string[] ToAddresses { get; private set; } = [];
    /// <summary>Carbon-copy recipients of the original message; null/empty when there were none.</summary>
    public string[]? CcAddresses { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public string Subject { get; private set; } = "";
    public string Body { get; private set; } = "";
    /// <summary>HTML version of the body (recruiter rich text); null for inbound or plain-only mail.</summary>
    public string? BodyHtml { get; private set; }
    public string? ProviderMessageId { get; private set; }
    public DateTime SentAtUtc { get; private set; }
    public DateTime BodyExpiresAtUtc { get; private set; }
    public DateTime? BodyRedactedAtUtc { get; private set; }
    public ICollection<StoredEmailAttachment> Attachments { get; private set; } = new List<StoredEmailAttachment>();

    private EmailMessage() { }

    public EmailMessage(
        Guid threadId,
        EmailDirection direction,
        string messageId,
        string fromAddress,
        string toAddress,
        string subject,
        string body,
        DateTime sentAtUtc,
        string? inReplyTo = null,
        string? references = null,
        string? providerMessageId = null,
        DateTime? bodyExpiresAtUtc = null,
        IEnumerable<string>? otherToAddresses = null,
        string? idempotencyKey = null,
        string? bodyHtml = null,
        IEnumerable<string>? ccAddresses = null)
    {
        if (threadId == Guid.Empty)
            throw new ArgumentException("ThreadId is required.", nameof(threadId));

        ThreadId = threadId;
        Direction = direction;
        MessageId = Normalize(messageId, MessageIdMaxLength, nameof(messageId));
        FromAddress = Normalize(fromAddress, AddressMaxLength, nameof(fromAddress));
        ToAddress = Normalize(toAddress, AddressMaxLength, nameof(toAddress));
        ToAddresses =
        [
            ToAddress,
            .. (otherToAddresses ?? []).Select(address => Normalize(address, AddressMaxLength, nameof(otherToAddresses))),
        ];
        var cc = (ccAddresses ?? [])
            .Select(address => address?.Trim() ?? "")
            .Where(address => address.Length > 0)
            .Select(address => Normalize(address, AddressMaxLength, nameof(ccAddresses)))
            .Where(address => !address.Equals(ToAddress, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        CcAddresses = cc.Length > 0 ? cc : null;
        IdempotencyKey = Trim(idempotencyKey, IdempotencyKeyMaxLength);
        Subject = Normalize(subject, SubjectMaxLength, nameof(subject));
        Body = Normalize(body, int.MaxValue, nameof(body));
        BodyHtml = Trim(bodyHtml, int.MaxValue);
        SentAtUtc = sentAtUtc;
        InReplyTo = Trim(inReplyTo, MessageIdMaxLength);
        References = Trim(references, ReferencesMaxLength);
        ProviderMessageId = Trim(providerMessageId, MessageIdMaxLength);
        BodyExpiresAtUtc = bodyExpiresAtUtc ?? sentAtUtc.Add(EmailRetentionPolicy.BodyRetention);
    }

    public bool IsBodyExpired(DateTime nowUtc) =>
        BodyRedactedAtUtc is null && nowUtc >= BodyExpiresAtUtc;

    public void RedactBody()
    {
        if (BodyRedactedAtUtc is not null)
            return;

        Body = "[redacted]";
        BodyHtml = null;
        BodyRedactedAtUtc = DateTime.UtcNow;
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
