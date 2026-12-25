using Microsoft.Extensions.Configuration;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

public class LocalEmailAttachmentStoreTests
{
    private static IConfiguration Config(string? root) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["EMAIL_ATTACHMENT_PATH"] = root })
            .Build();

    [Fact]
    public async Task Save_writes_the_file_and_returns_a_key()
    {
        var root = Path.Combine(Path.GetTempPath(), "job-platform-email-attachments", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalEmailAttachmentStore(Config(root));
            var messageId = Guid.NewGuid();

            var (key, size) = await store.SaveAsync(
                messageId, "  cv.pdf  ", "application/pdf", [1, 2, 3], CancellationToken.None);

            Assert.StartsWith($"{messageId:N}/", key, StringComparison.Ordinal);
            Assert.EndsWith("-cv.pdf", key, StringComparison.Ordinal);
            Assert.Equal(3, size);
            Assert.True(File.Exists(Path.Combine(root, key)));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Save_without_a_configured_path_uses_the_application_directory()
    {
        var store = new LocalEmailAttachmentStore(Config(""));

        var (key, _) = await store.SaveAsync(Guid.NewGuid(), "a.pdf", "application/pdf", [1], CancellationToken.None);

        var path = Path.Combine(AppContext.BaseDirectory, "data", "email-attachments", key);
        Assert.True(File.Exists(path));
        store.Delete(key);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_hostile_or_overlong_file_name_is_made_safe_for_disk()
    {
        var root = Path.Combine(Path.GetTempPath(), "job-platform-email-attachments", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalEmailAttachmentStore(Config(root));

            var (key, _) = await store.SaveAsync(
                Guid.NewGuid(), "../../" + new string('ệ', 250) + ":?.pdf", "application/pdf", [7], CancellationToken.None);

            Assert.Matches("^[0-9a-f]{32}/[0-9a-f]{32}-_+\\.pdf$", key);
            using var content = store.OpenRead(key);
            Assert.Equal(7, content!.ReadByte());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Keys_outside_the_root_are_refused()
    {
        var store = new LocalEmailAttachmentStore(Config(Path.GetTempPath()));

        Assert.Throws<InvalidOperationException>(() => store.OpenRead("../secret"));
        Assert.Throws<InvalidOperationException>(() => store.Delete("../secret"));
    }

    [Fact]
    public async Task Save_with_empty_content_is_not_allowed_by_the_entity()
    {
        var root = Path.Combine(Path.GetTempPath(), "job-platform-email-attachments", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalEmailAttachmentStore(Config(root));

            var (key, size) = await store.SaveAsync(
                Guid.NewGuid(), "empty.txt", "text/plain", [], CancellationToken.None);

            Assert.Equal(0, size);
            Assert.True(File.Exists(Path.Combine(root, key)));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
