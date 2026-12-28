using System.Net;
using System.Text;

namespace Notif.Core.Email;

/// <summary>
/// Allowlist HTML sanitizer for recruiter-authored mail (and anything else stored/rendered as
/// rich text). A small tokenizer keeps only the tags the web editor produces, keeps a safe href on
/// links, and removes dangerous containers (script, style, iframe, svg, ...) with their content.
/// Mirrors the app-svc sanitizer; the web client sanitizes again before rendering.
/// </summary>
public static class EmailHtml
{
    public const int MaxLength = 200_000;

    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "br", "strong", "b", "em", "i", "u", "s", "strike", "ul", "ol", "li", "a", "blockquote",
        "code", "pre", "h1", "h2", "h3", "h4", "div", "hr",
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase) { "br", "hr" };

    private static readonly HashSet<string> DropContentTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "iframe", "object", "embed", "form", "svg", "math", "template", "noscript",
        "textarea", "select", "option", "title", "head", "frameset", "applet", "canvas", "audio", "video",
        "xmp", "plaintext", "noembed", "noframes",
    };

    public static string Sanitize(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "";

        var output = new StringBuilder(html.Length);
        string? skipTag = null;
        var skipDepth = 0;
        var openAnchors = 0;
        var droppedAnchors = 0;
        var index = 0;
        while (index < html.Length)
        {
            var lt = html.IndexOf('<', index);
            if (lt < 0)
            {
                if (skipTag is null)
                    output.Append(html, index, html.Length - index);
                break;
            }
            if (lt > index && skipTag is null)
                output.Append(html, index, lt - index);

            if (string.CompareOrdinal(html, lt, "<!--", 0, 4) == 0)
            {
                var end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                index = end < 0 ? html.Length : end + 3;
                continue;
            }
            if (lt + 1 < html.Length && (html[lt + 1] == '!' || html[lt + 1] == '?'))
            {
                var end = html.IndexOf('>', lt + 2);
                index = end < 0 ? html.Length : end + 1;
                continue;
            }

            if (!TryReadTag(html, lt, out var tagEnd, out var rawName, out var attributes, out var selfClosing, out var closing))
            {
                if (skipTag is null)
                    output.Append("&lt;");
                index = lt + 1;
                continue;
            }

            var name = rawName.ToLowerInvariant();
            index = tagEnd + 1;

            if (skipTag is not null)
            {
                if (name == skipTag)
                {
                    if (closing)
                    {
                        skipDepth--;
                        if (skipDepth == 0)
                            skipTag = null;
                    }
                    else if (!selfClosing)
                    {
                        skipDepth++;
                    }
                }
                continue;
            }

            if (DropContentTags.Contains(name))
            {
                if (!closing && !selfClosing)
                {
                    skipTag = name;
                    skipDepth = 1;
                }
                continue;
            }

            if (!AllowedTags.Contains(name))
                continue;

            if (closing)
            {
                if (name == "a")
                {
                    if (droppedAnchors > 0)
                    {
                        droppedAnchors--;
                        continue;
                    }
                    if (openAnchors > 0)
                    {
                        openAnchors--;
                        output.Append("</a>");
                    }
                    continue;
                }
                if (!VoidTags.Contains(name))
                    output.Append("</").Append(name).Append('>');
                continue;
            }

            if (VoidTags.Contains(name))
            {
                output.Append('<').Append(name).Append('>');
                continue;
            }

            if (name == "a")
            {
                var href = attributes.TryGetValue("href", out var raw) ? NormalizeHref(raw) : null;
                if (href is null)
                {
                    droppedAnchors++;
                    continue;
                }
                openAnchors++;
                output.Append("<a href=\"").Append(WebUtility.HtmlEncode(href)).Append("\" rel=\"noopener noreferrer\" target=\"_blank\">");
                continue;
            }

            output.Append('<').Append(name).Append('>');
        }

        return output.ToString().Trim();
    }

    public static string ToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "";

        // Strip unsafe tags and their content first so script/style text never shows up as "content".
        var safe = Sanitize(html);
        if (safe.Length == 0)
            return "";

        var text = new StringBuilder(safe.Length);
        var inTag = false;
        foreach (var c in safe)
        {
            if (c == '<')
            {
                inTag = true;
                text.Append(' ');
                continue;
            }
            if (c == '>')
            {
                inTag = false;
                continue;
            }
            if (!inTag)
                text.Append(c);
        }
        var decoded = WebUtility.HtmlDecode(text.ToString()).Replace('\u00a0', ' ');
        var compact = new StringBuilder(decoded.Length);
        var pendingSpace = false;
        foreach (var c in decoded)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = compact.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                compact.Append(' ');
                pendingSpace = false;
            }
            compact.Append(c);
        }
        return compact.ToString();
    }

    public static bool HasText(string? html) => ToPlainText(html).Length > 0;

    private static string? NormalizeHref(string raw)
    {
        var decoded = WebUtility.HtmlDecode(raw).Trim();
        if (decoded.Length == 0)
            return null;

        var compact = new StringBuilder(decoded.Length);
        foreach (var c in decoded)
        {
            if (!char.IsControl(c) && !char.IsWhiteSpace(c))
                compact.Append(c);
        }
        var schemeCheck = compact.ToString();
        if (!schemeCheck.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && !schemeCheck.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !schemeCheck.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            return null;

        return decoded;
    }

    private static bool TryReadTag(
        string input,
        int lt,
        out int end,
        out string name,
        out Dictionary<string, string> attributes,
        out bool selfClosing,
        out bool closing)
    {
        end = -1;
        name = "";
        attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        selfClosing = false;
        closing = false;

        var i = lt + 1;
        if (i >= input.Length)
            return false;
        closing = input[i] == '/';
        if (closing)
            i++;
        // HTML only starts a tag with an ASCII letter right after '<' (or '</'); "< b" is text.
        if (i >= input.Length || !char.IsAsciiLetter(input[i]))
            return false;

        var nameStart = i;
        while (i < input.Length && (char.IsLetterOrDigit(input[i]) || input[i] == '-' || input[i] == ':' || input[i] == '_'))
            i++;
        name = input[nameStart..i];

        while (i < input.Length)
        {
            var c = input[i];
            if (c == '>')
            {
                end = i;
                return true;
            }
            if (char.IsWhiteSpace(c) || c == '/')
            {
                if (c == '/' && i + 1 < input.Length && input[i + 1] == '>')
                    selfClosing = true;
                i++;
                continue;
            }

            var attrStart = i;
            while (i < input.Length && !char.IsWhiteSpace(input[i]) && input[i] != '=' && input[i] != '>' && input[i] != '/')
                i++;
            if (i == attrStart)
            {
                i++;
                continue;
            }
            var attrName = input[attrStart..i];
            while (i < input.Length && char.IsWhiteSpace(input[i]))
                i++;
            var value = "";
            if (i < input.Length && input[i] == '=')
            {
                i++;
                while (i < input.Length && char.IsWhiteSpace(input[i]))
                    i++;
                if (i < input.Length && (input[i] == '"' || input[i] == '\''))
                {
                    var quote = input[i];
                    i++;
                    var valueStart = i;
                    while (i < input.Length && input[i] != quote)
                        i++;
                    value = input[valueStart..i];
                    if (i < input.Length)
                        i++;
                }
                else
                {
                    var valueStart = i;
                    while (i < input.Length && !char.IsWhiteSpace(input[i]) && input[i] != '>')
                        i++;
                    value = input[valueStart..i];
                }
            }
            if (attrName.Length > 0 && !attributes.ContainsKey(attrName))
                attributes[attrName] = value;
        }

        return false;
    }
}
