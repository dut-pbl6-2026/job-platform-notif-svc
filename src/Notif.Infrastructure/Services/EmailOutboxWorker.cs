using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Notif.Core.Email;

namespace Notif.Infrastructure.Services;

public sealed class EmailOutboxWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<EmailOutboxWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<EmailOutboxProcessor>();
                var result = await processor.ProcessNextAsync(DateTime.UtcNow, stoppingToken);

                switch (result.Outcome)
                {
                    case EmailOutboxOutcome.Idle:
                        await Task.Delay(IdleDelay, stoppingToken);
                        break;
                    case EmailOutboxOutcome.RetryScheduled:
                        logger.LogWarning(
                            "Email outbox message {MessageId} failed and will retry: {Error}",
                            result.MessageId, result.Error);
                        break;
                    case EmailOutboxOutcome.GivenUp:
                        logger.LogError(
                            "Email outbox message {MessageId} gave up after retries: {Error}",
                            result.MessageId, result.Error);
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Email outbox worker iteration failed.");
                await Task.Delay(IdleDelay, stoppingToken);
            }
        }
    }
}
