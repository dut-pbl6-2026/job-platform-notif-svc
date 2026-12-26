using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

/// <summary>The hosted outbox and retention loops on PostgreSQL: set TEST_POSTGRES or run one on localhost:5432.</summary>
public class EmailWorkerTests
{
    [Fact]
    public async Task HostedWorkers_DeliverQueuedMailAndApplyRetention()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using (var db = database.Context())
        {
            db.EmailOutboxMessages.Add(new EmailOutboxMessage(
                "due", "candidate@example.test", "Due", "<p>x</p>", "x", DateTime.UtcNow));
            var thread = new EmailThread(Guid.NewGuid(), "Old", "app-old@reply.example.test");
            db.EmailThreads.Add(thread);
            db.EmailMessages.Add(new EmailMessage(
                thread.Id, EmailDirection.Inbound, "<old@example.test>", "a@example.test", "b@example.test",
                "Old", "Old body", DateTime.UtcNow.AddDays(-366)));
            await db.SaveChangesAsync();
        }

        var sender = new RecordingEmailSender();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        builder.Services.AddDbContext<NotifDbContext>(o => o.UseNpgsql(database.ConnectionString));
        builder.Services.AddSingleton<INotificationService>(sender);
        builder.Services.AddSingleton<IEmailAttachmentStore, LocalEmailAttachmentStore>();
        builder.Services.AddScoped<IEmailOutboxStore, EfEmailOutboxStore>();
        builder.Services.AddScoped<EmailOutboxProcessor>();
        builder.Services.AddScoped<EmailRetention>();
        builder.Services.AddHostedService<EmailOutboxWorker>();
        builder.Services.AddHostedService<EmailRetentionWorker>();
        using var host = builder.Build();

        await host.StartAsync();
        var done = false;
        for (var attempt = 0; attempt < 200 && !done; attempt++)
        {
            await Task.Delay(50);
            await using var db = database.Context();
            done = await db.EmailOutboxMessages.AnyAsync(m => m.Status == EmailOutboxStatus.Sent)
                   && await db.EmailMessages.AnyAsync(m => m.Body == "[redacted]");
        }

        await host.StopAsync();
        Assert.True(done);
        Assert.Equal(["candidate@example.test"], sender.Recipients);
    }
}
