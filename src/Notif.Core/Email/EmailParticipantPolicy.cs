using Notif.Core.Entities;

namespace Notif.Core.Email;

public static class EmailParticipantPolicy
{
    public static IReadOnlyList<string> Recipients(
        IEnumerable<string?> addresses,
        string? callerEmail,
        string? replyAlias)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(callerEmail))
            excluded.Add(callerEmail.Trim());

        if (!string.IsNullOrWhiteSpace(replyAlias))
            excluded.Add(replyAlias.Trim());

        var replyDomain = replyAlias?.LastIndexOf('@') is >= 0
            ? replyAlias[(replyAlias.LastIndexOf('@') + 1)..]
            : null;

        return addresses
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address!.Trim())
            .Where(address => !excluded.Contains(address))
            .Where(address => replyDomain is null
                              || !address.EndsWith("@" + replyDomain, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string ReplySubject(string subject)
    {
        var reply = subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? subject : $"Re: {subject}";
        return reply.Length <= EmailMessage.SubjectMaxLength ? reply : reply[..EmailMessage.SubjectMaxLength];
    }
}
