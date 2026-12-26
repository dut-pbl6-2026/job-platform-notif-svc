using Microsoft.Extensions.Configuration;
using Notif.Core.Email;

namespace Notif.Infrastructure.Services;

public sealed class LocalEmailAttachmentStore(IConfiguration config) : IEmailAttachmentStore
{
    private const int MaxStoredNameLength = 100;

    private string Root
    {
        get
        {
            var configured = config[EmailSettings.AttachmentPathKey];
            return Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(AppContext.BaseDirectory, "data", "email-attachments")
                : configured);
        }
    }

    public async Task<(string StorageKey, long SizeBytes)> SaveAsync(
        Guid messageId,
        string fileName,
        string contentType,
        byte[] content,
        CancellationToken cancellationToken)
    {
        if (messageId == Guid.Empty)
            throw new ArgumentException("MessageId is required.", nameof(messageId));
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentNullException.ThrowIfNull(content);

        var storageKey = $"{messageId:N}/{Guid.NewGuid():N}-{DiskName(fileName)}";
        var path = Resolve(storageKey);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content, cancellationToken);

        return (storageKey, content.LongLength);
    }

    public Stream? OpenRead(string storageKey)
    {
        var path = Resolve(storageKey);
        return File.Exists(path) ? File.OpenRead(path) : null;
    }

    public void Delete(string storageKey)
    {
        var path = Resolve(storageKey);
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
            return;

        File.Delete(path);
        if (!Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    private string Resolve(string storageKey)
    {
        var root = Root;
        var path = Path.GetFullPath(Path.Combine(root, storageKey));
        return path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? path
            : throw new InvalidOperationException("The storage key points outside the attachment root.");
    }

    // The sender chooses the file name: keep it short and free of characters a file system rejects.
    private static string DiskName(string fileName)
    {
        var safe = new string(Path.GetFileName(fileName.Trim())
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')
            .ToArray());
        if (safe.Length == 0)
            throw new ArgumentException("File name is required.", nameof(fileName));

        return safe.Length <= MaxStoredNameLength ? safe : safe[^MaxStoredNameLength..];
    }
}
