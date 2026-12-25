using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

/// <summary>EMAIL-05 on PostgreSQL: set TEST_POSTGRES or run one on localhost:5432.</summary>
public class EmailRetentionTests
{
    private static async Task<EmailRetentionResult> RunAsync(EmailTestHost host, DateTime now)
    {
        await using var db = host.Db();
        var retention = new EmailRetention(
            db, new LocalEmailAttachmentStore(host.Config), NullLogger<EmailRetention>.Instance);
        return await retention.RunAsync(now, CancellationToken.None);
    }

    [Fact]
    public async Task AfterOneYear_BodiesAreRedactedAndFilesDeleted()
    {
        await using var host = await EmailTestHost.StartAsync();
        await host.SendInternalAsync(new
        {
            to = "candidate@example.test",
            subject = "Interview",
            html = "<p>secret</p>",
            icsContent = "BEGIN:VCALENDAR",
            applicationId = Guid.NewGuid(),
        });
        string file;
        await using (var db = host.Db())
        {
            file = Path.Combine(host.AttachmentRoot, (await db.EmailAttachments.SingleAsync()).StorageKey);
        }

        Assert.Equal(new EmailRetentionResult(0, 0, 0), await RunAsync(host, DateTime.UtcNow.AddDays(364)));
        Assert.True(File.Exists(file));

        Assert.Equal(new EmailRetentionResult(1, 1, 1), await RunAsync(host, DateTime.UtcNow.AddDays(366)));
        Assert.Equal(new EmailRetentionResult(0, 0, 0), await RunAsync(host, DateTime.UtcNow.AddDays(366)));

        Assert.False(File.Exists(file));
        await using var after = host.Db();
        Assert.Empty(await after.EmailAttachments.ToListAsync());
        Assert.Equal("[redacted]", (await after.EmailMessages.SingleAsync()).Body);
        var outbox = await after.EmailOutboxMessages.SingleAsync();
        Assert.Equal("[redacted]", outbox.HtmlBody);
        Assert.Equal("[redacted]", outbox.TextBody);
        Assert.Null(outbox.AttachmentContent);
        Assert.Null(outbox.AttachmentFileName);
        Assert.Equal(EmailOutboxStatus.Failed, outbox.Status);
    }

    [Fact]
    public async Task AnExpiredAttachment_IsNotServedBeforeTheWorkerRuns()
    {
        await using var host = await EmailTestHost.StartAsync();
        var user = host.AddUser("candidate@example.test");
        await host.SendInternalAsync(new
        {
            to = "candidate@example.test",
            subject = "Interview",
            html = "<p>x</p>",
            icsContent = "BEGIN:VCALENDAR",
            applicationId = Guid.NewGuid(),
        });
        await using var db = host.Db();
        await db.Database.ExecuteSqlRawAsync(
            """UPDATE email_messages SET "BodyExpiresAtUtc" = now() - interval '1 second'""");
        var attachment = await db.EmailAttachments.Include(a => a.Message).SingleAsync();

        var response = await host.AsAsync(
            user, HttpMethod.Get, $"/threads/{attachment.Message!.ThreadId}/attachments/{attachment.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
