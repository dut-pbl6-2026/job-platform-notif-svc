using MimeKit;
using Notif.Core.Entities;

namespace Notif.Infrastructure.Services;

/// <summary>Reduces RFC 5322 address forms (<c>Name &lt;addr&gt;</c>, lists, groups) to bare lower-case addresses.</summary>
public static class EmailAddresses
{
    public static IReadOnlyList<string> ParseList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !InternetAddressList.TryParse(value, out var list))
            return [];

        return list.Mailboxes
            .Select(mailbox => mailbox.Address.Trim().ToLowerInvariant())
            .Where(IsAddress)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <returns>The address, or <c>null</c> unless the value names exactly one valid mailbox.</returns>
    public static string? ParseSingle(string? value) =>
        ParseList(value) is [var only] ? only : null;

    public static bool IsOnDomain(string address, string? domain) =>
        !string.IsNullOrWhiteSpace(domain)
        && address.EndsWith("@" + domain.Trim().Trim('.'), StringComparison.OrdinalIgnoreCase);

    private static bool IsAddress(string address)
    {
        var at = address.LastIndexOf('@');
        return at > 0 && at < address.Length - 1 && address.Length <= EmailMessage.AddressMaxLength;
    }
}
