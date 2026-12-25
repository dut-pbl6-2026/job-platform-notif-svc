using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Notif.Infrastructure.Services;

public sealed class EmailRetentionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<EmailRetentionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var retention = scope.ServiceProvider.GetRequiredService<EmailRetention>();
                var result = await retention.RunAsync(DateTime.UtcNow, stoppingToken);

                if (result != new EmailRetentionResult(0, 0, 0))
                {
                    logger.LogInformation(
                        "Email retention: {Messages} bodies redacted, {Attachments} attachments deleted, {Outbox} outbox bodies redacted.",
                        result.Messages, result.Attachments, result.OutboxMessages);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Email retention iteration failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
