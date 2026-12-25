namespace Notif.Core.Email;

public static class EmailRetentionPolicy
{
    public static readonly TimeSpan BodyRetention = TimeSpan.FromDays(365);

    public static DateTime BodyExpiresAt(DateTime createdAtUtc) => createdAtUtc + BodyRetention;

    public static bool IsBodyExpired(DateTime createdAtUtc, DateTime nowUtc) =>
        nowUtc >= BodyExpiresAt(createdAtUtc);
}
