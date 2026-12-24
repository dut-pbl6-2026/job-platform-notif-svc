using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Notif.Infrastructure.Services;

namespace Notif.Infrastructure.Workers;

/// <summary>Checks once a minute for recruiters whose application digest is due.</summary>
public sealed class RecruiterDigestWorker : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    private readonly RecruiterDigestService _digest;
    private readonly ILogger<RecruiterDigestWorker> _logger;

    public RecruiterDigestWorker(RecruiterDigestService digest, ILogger<RecruiterDigestWorker> logger)
    {
        _digest = digest;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try
            {
                var sent = await _digest.SendDueAsync(DateTime.UtcNow, stoppingToken);
                if (sent > 0)
                    _logger.LogInformation("Sent {Count} recruiter digest(s).", sent);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The database or SMTP is down: the rows stay unsent and the next tick tries again.
                _logger.LogError(ex, "Recruiter digest run failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
