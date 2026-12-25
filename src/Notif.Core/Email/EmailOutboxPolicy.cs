namespace Notif.Core.Email;

public static class EmailOutboxPolicy
{
    public const int MaxAttempts = 8;

    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(4),
        TimeSpan.FromMinutes(8),
        TimeSpan.FromMinutes(16),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromMinutes(30),
    ];

    public static TimeSpan DelayFor(int attempt) =>
        Delays[Math.Clamp(attempt - 1, 0, Delays.Length - 1)];

    public static bool ShouldGiveUp(int attempts) => attempts >= MaxAttempts;

    public static DateTime? NextAttemptAt(int attempts, DateTime nowUtc) =>
        ShouldGiveUp(attempts) ? null : nowUtc + DelayFor(attempts);
}
