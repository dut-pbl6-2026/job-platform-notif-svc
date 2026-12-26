using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Notif.Core.Interfaces;
using Notif.Core.Templates;
using Notif.Infrastructure.Data;
using SharedKernel.Kafka;

namespace Notif.Infrastructure.Services;

/// <summary>
/// Sends each recruiter one email about their new applications. A recruiter is due when their oldest
/// unsent application has waited <see cref="Window"/> (RECRUITER_DIGEST_MINUTES, default 30): all their
/// unsent applications go into that email, so two digests to one recruiter are at least a window apart.
/// Delivery goes through <see cref="NotificationDelivery"/> keyed on the oldest application, so a crash
/// between sending and stamping the rows does not send the same digest twice.
/// </summary>
public class RecruiterDigestService
{
    public const string EventType = "recruiter.digest";

    private readonly IServiceProvider _services;
    private readonly ILogger<RecruiterDigestService> _logger;
    private readonly string? _webBaseUrl;

    public RecruiterDigestService(IServiceProvider services, IConfiguration configuration, ILogger<RecruiterDigestService> logger)
    {
        _services = services;
        _logger = logger;
        _webBaseUrl = string.IsNullOrWhiteSpace(configuration["NOTIF_BASE_URL"]) ? null : configuration["NOTIF_BASE_URL"]!.Trim();
        Window = int.TryParse(configuration["RECRUITER_DIGEST_MINUTES"], out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : TimeSpan.FromMinutes(30);
    }

    public TimeSpan Window { get; }

    /// <summary>Sends every digest that is due at <paramref name="nowUtc"/>. Returns how many were sent.</summary>
    public async Task<int> SendDueAsync(DateTime nowUtc, CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NotifDbContext>();
        var lookup = scope.ServiceProvider.GetRequiredService<IUserEmailLookup>();
        var sender = scope.ServiceProvider.GetRequiredService<INotificationService>();

        var dueBefore = nowUtc - Window;
        var due = await db.RecruiterApplicationNotices
            .Where(n => n.DigestedAt == null)
            .GroupBy(n => n.RecruiterId)
            .Where(g => g.Min(n => n.SubmittedAt) <= dueBefore)
            .Select(g => g.Key)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var recruiterId in due)
        {
            var notices = await db.RecruiterApplicationNotices
                .Where(n => n.RecruiterId == recruiterId && n.DigestedAt == null)
                .OrderBy(n => n.SubmittedAt).ThenBy(n => n.Id)
                .ToListAsync(ct);
            if (notices.Count == 0)
                continue;

            string? email;
            try
            {
                email = await lookup.FindEmailAsync(recruiterId, ct);
            }
            catch (UserEmailLookupUnavailableException ex)
            {
                _logger.LogWarning(
                    "Recruiter email lookup unavailable for {RecruiterId}; digest of {Count} application(s) waits for the next run. Reason={Reason}",
                    recruiterId, notices.Count, ex.Message);
                continue;
            }

            if (string.IsNullOrWhiteSpace(email))
            {
                // Permanent: auth-svc does not know this user, so the rows would wait forever.
                _logger.LogWarning(
                    "Recruiter {RecruiterId} not found in auth-svc; {Count} application notice(s) dropped without email.",
                    recruiterId, notices.Count);
                foreach (var notice in notices)
                    notice.MarkDigested(nowUtc);
                await db.SaveChangesAsync(ct);
                continue;
            }

            var jobs = notices
                .GroupBy(n => n.JobId)
                .Select(g => new EmailTemplates.DigestJob(g.Key, g.Last().JobTitle, g.Count()))
                .ToList();
            var (subject, html, text) = EmailTemplates.RecruiterDigestToRecruiter(jobs, _webBaseUrl);

            var outcome = await NotificationDelivery.SendAndLogAsync(
                db, sender, _logger, Guid.NewGuid(), recruiterId, EventType, "digest",
                email, subject, html, text, EmailTemplates.RecruiterDigest, ct,
                idempotencyKey: notices[0].Id.ToString());
            if (outcome != MessageOutcome.Handled)
                continue;

            foreach (var notice in notices)
                notice.MarkDigested(nowUtc);
            await db.SaveChangesAsync(ct);
            sent++;
        }

        return sent;
    }
}
