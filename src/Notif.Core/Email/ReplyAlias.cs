namespace Notif.Core.Email;

public static class ReplyAlias
{
    public const string Prefix = "app-";

    public static string Create(Guid threadId, string domain)
    {
        if (threadId == Guid.Empty)
            throw new ArgumentException("ThreadId is required.", nameof(threadId));

        ArgumentException.ThrowIfNullOrWhiteSpace(domain);

        return $"{Prefix}{threadId:N}@{domain.Trim().Trim('.')}";
    }

    public static Guid? Parse(string? address, string domain)
    {
        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(domain))
            return null;

        var at = address.LastIndexOf('@');
        if (at <= 0 || at == address.Length - 1)
            return null;

        var host = address[(at + 1)..].Trim().Trim('.');
        if (!string.Equals(host, domain.Trim().Trim('.'), StringComparison.OrdinalIgnoreCase))
            return null;

        var local = address[..at].Trim();
        if (!local.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        return Guid.TryParseExact(local[Prefix.Length..], "N", out var threadId) ? threadId : null;
    }
}
