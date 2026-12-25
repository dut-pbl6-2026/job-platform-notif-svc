using SharedKernel;

namespace Notif.Core.Entities;

public class StoredEmailAttachment : Entity
{
    public const int FileNameMaxLength = 255;
    public const int ContentTypeMaxLength = 100;
    public const int StorageKeyMaxLength = 512;

    public Guid MessageId { get; private set; }
    public EmailMessage? Message { get; private set; }
    public string FileName { get; private set; } = "";
    public string ContentType { get; private set; } = "";
    public long SizeBytes { get; private set; }
    public string StorageKey { get; private set; } = "";

    private StoredEmailAttachment() { }

    public StoredEmailAttachment(Guid messageId, string fileName, string contentType, long sizeBytes, string storageKey)
    {
        if (messageId == Guid.Empty)
            throw new ArgumentException("MessageId is required.", nameof(messageId));
        if (sizeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), "SizeBytes must be positive.");

        MessageId = messageId;
        FileName = Normalize(fileName, FileNameMaxLength, nameof(fileName));
        ContentType = Normalize(contentType, ContentTypeMaxLength, nameof(contentType));
        SizeBytes = sizeBytes;
        StorageKey = Normalize(storageKey, StorageKeyMaxLength, nameof(storageKey));
    }

    private static string Normalize(string value, int maxLength, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            throw new ArgumentException($"Value cannot exceed {maxLength} characters.", parameter);
        return trimmed;
    }
}
