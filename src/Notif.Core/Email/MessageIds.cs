using Notif.Core.Entities;

namespace Notif.Core.Email;

/// <summary>RFC 5322 message identifiers, kept in their angle-bracket form.</summary>
public static class MessageIds
{
    public static string Create(string domain) => $"<{Guid.NewGuid():N}@{domain}>";

    public static string? Normalize(string? value)
    {
        var id = value?.Trim().Trim('<', '>').Trim();
        return string.IsNullOrEmpty(id) ? null : $"<{id}>";
    }

    public static IReadOnlyList<string> Split(string? references) =>
        (references ?? "")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .OfType<string>()
            .ToArray();

    /// <summary>A References value that fits the column, dropping the oldest ids first.</summary>
    public static string Join(IEnumerable<string> ids)
    {
        var kept = ids.Distinct(StringComparer.Ordinal).ToList();
        while (kept.Count > 0 && kept.Sum(id => id.Length + 1) - 1 > EmailMessage.ReferencesMaxLength)
            kept.RemoveAt(0);

        return string.Join(' ', kept);
    }

    /// <summary>The References value of an answer to a message.</summary>
    public static string Chain(string? references, string parentId) =>
        Join(Split(references).Append(parentId));
}
