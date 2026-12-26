namespace Notif.Core.Email;

public interface IEmailAttachmentStore
{
    Task<(string StorageKey, long SizeBytes)> SaveAsync(
        Guid messageId,
        string fileName,
        string contentType,
        byte[] content,
        CancellationToken cancellationToken);

    /// <returns><c>null</c> when the file does not exist.</returns>
    Stream? OpenRead(string storageKey);

    /// <summary>Removes the file. A file that is already gone is not an error.</summary>
    void Delete(string storageKey);
}
