using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Notif.Core.Email;

public static class InboundEmailSecurity
{
    public const string SignatureHeader = "X-Email-Signature";
    public const string TimestampHeader = "X-Email-Timestamp";

    public static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(5);

    /// <summary>Hex HMAC-SHA256 over <c>"{unix seconds}." + raw body</c>.</summary>
    public static string ComputeSignature(string secret, long timestamp, ReadOnlySpan<byte> rawBody)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.ASCII.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + "."));
        hmac.AppendData(rawBody);

        return Convert.ToHexString(hmac.GetHashAndReset()).ToLowerInvariant();
    }

    public static bool VerifySignature(
        string? provided,
        string? timestamp,
        string? secret,
        ReadOnlySpan<byte> rawBody,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(provided) || string.IsNullOrWhiteSpace(secret)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs(now.ToUnixTimeSeconds() - seconds) > (long)ReplayWindow.TotalSeconds)
            return false;

        var expected = ComputeSignature(secret, seconds, rawBody);

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(provided.Trim().ToLowerInvariant()),
            Encoding.ASCII.GetBytes(expected));
    }
}

public static class EmailThreadMatcher
{
    public static Guid? Match(
        Guid? aliasThreadId,
        IEnumerable<string?> references,
        IReadOnlyDictionary<string, Guid> messageIdToThread)
    {
        if (aliasThreadId is not null)
            return aliasThreadId;

        foreach (var reference in references)
        {
            if (string.IsNullOrWhiteSpace(reference))
                continue;

            if (messageIdToThread.TryGetValue(reference.Trim(), out var threadId))
                return threadId;
        }

        return null;
    }
}
