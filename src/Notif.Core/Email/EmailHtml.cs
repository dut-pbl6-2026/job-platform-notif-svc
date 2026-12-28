using System.Net;
using System.Text.RegularExpressions;

namespace Notif.Core.Email;

/// <summary>
/// Minimal HTML policy for recruiter-authored mail: strips active content (scripts, frames, event
/// handlers, javascript:/data: URLs, inline styles) before the HTML is stored, displayed in the inbox
/// or sent. Not a full sanitizer; the web editor only produces the same small tag set.
/// </summary>
public static class EmailHtml
{
    public const int MaxLength = 200_000;

    private static readonly Regex CommentRegex =
        new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex DangerousBlockRegex =
        new(@"<\s*(script|style|iframe|object|embed|form|meta|link|base|template|noscript)\b[^>]*>.*?<\s*/\s*\1\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex DangerousTagRegex =
        new(@"<\s*/?\s*(script|style|iframe|object|embed|form|meta|link|base|template|noscript|input|button|textarea|select|svg|math|img|picture|source|video|audio)\b[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EventHandlerRegex =
        new(@"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DangerousUrlRegex =
        new(@"(href|src)\s*=\s*(?:""\s*|'\s*)?(?:javascript|data|vbscript|file)\s*:[^""'\s>]*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StyleAttributeRegex =
        new(@"\s+style\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    public static string Sanitize(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "";

        var value = CommentRegex.Replace(html, "");
        value = DangerousBlockRegex.Replace(value, "");
        value = DangerousTagRegex.Replace(value, "");
        value = EventHandlerRegex.Replace(value, "");
        value = DangerousUrlRegex.Replace(value, "$1=\"#\"");
        value = StyleAttributeRegex.Replace(value, "");
        return value.Trim();
    }

    public static string ToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "";

        var text = TagRegex.Replace(html, " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ');
        return WhitespaceRegex.Replace(text, " ").Trim();
    }

    public static bool HasText(string? html) => !string.IsNullOrWhiteSpace(ToPlainText(html));
}
