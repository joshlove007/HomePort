using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace HomePort.Web.Announcements;

/// <summary>
/// Announcement text in a small markdown-like dialect: <c>**bold**</c>, <c>*italic*</c> or <c>_italic_</c>,
/// <c>`code`</c>, <c>[label](https://…)</c> links, lines starting with <c>- </c> as a list, a blank line between
/// paragraphs. Everything else is text: the result only ever holds the tags written here, with every character the
/// admin typed HTML-encoded, so markup in an announcement shows as text and can't run.
/// </summary>
internal static partial class AnnouncementText
{
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    public static string ToHtml(string? text)
    {
        var html = new StringBuilder();
        List<string> paragraph = [];
        List<string> list = [];
        foreach (var raw in (text ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                FlushParagraph(html, paragraph);
                FlushList(html, list);
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph(html, paragraph);
                list.Add(line[2..].TrimStart());
            }
            else
            {
                FlushList(html, list);
                paragraph.Add(line);
            }
        }

        FlushParagraph(html, paragraph);
        FlushList(html, list);
        return html.ToString();
    }

    /// <summary>
    /// The same text on one line without its markup (a link keeps its label), for the banner's one-line view. Plain
    /// text: the caller encodes it like any other.
    /// </summary>
    public static string ToPlain(string? text) => string.Join(' ', (text ?? string.Empty).ReplaceLineEndings("\n").Split('\n')
        .Select(raw => raw.Trim())
        .Where(line => line.Length > 0)
        .Select(line => line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal) ? line[2..].TrimStart() : line)
        .Select(line => Token().Replace(line, match =>
            match.Groups["code"].Success ? match.Groups["code"].Value
            : match.Groups["bold"].Success ? match.Groups["bold"].Value
            : match.Groups["em"].Success ? match.Groups["em"].Value
            : SafeHref(match.Groups["url"].Value) is not null ? match.Groups["label"].Value
            : match.Value)));

    private static void FlushParagraph(StringBuilder html, List<string> lines)
    {
        if (lines.Count == 0)
        {
            return;
        }

        html.Append("<p>").AppendJoin("<br>", lines.Select(Inline)).Append("</p>");
        lines.Clear();
    }

    private static void FlushList(StringBuilder html, List<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        html.Append("<ul>");
        foreach (var item in items)
        {
            html.Append("<li>").Append(Inline(item)).Append("</li>");
        }

        html.Append("</ul>");
        items.Clear();
    }

    private static string Inline(string text)
    {
        var html = new StringBuilder();
        var last = 0;
        foreach (Match match in Token().Matches(text))
        {
            html.Append(Encoder.Encode(text[last..match.Index]));
            last = match.Index + match.Length;
            if (match.Groups["code"].Success)
            {
                html.Append("<code>").Append(Encoder.Encode(match.Groups["code"].Value)).Append("</code>");
            }
            else if (match.Groups["bold"].Success)
            {
                html.Append("<strong>").Append(Encoder.Encode(match.Groups["bold"].Value)).Append("</strong>");
            }
            else if (match.Groups["em"].Success)
            {
                html.Append("<em>").Append(Encoder.Encode(match.Groups["em"].Value)).Append("</em>");
            }
            else if (SafeHref(match.Groups["url"].Value) is { } href)
            {
                var external = !href.StartsWith('/');
                html.Append("<a href=\"").Append(Encoder.Encode(href)).Append('"')
                    .Append(external ? " target=\"_blank\" rel=\"noopener noreferrer\"" : string.Empty)
                    .Append('>').Append(Encoder.Encode(match.Groups["label"].Value)).Append("</a>");
            }
            else
            {
                html.Append(Encoder.Encode(match.Value));
            }
        }

        html.Append(Encoder.Encode(text[last..]));
        return html.ToString();
    }

    /// <summary>A link target that can't run anything: http(s) or mailto, or a path on HomePort itself.</summary>
    internal static string? SafeHref(string url)
    {
        if (url.StartsWith('/'))
        {
            return Auth.ReturnUrls.IsLocalPath(url) ? url : null;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeMailto)
            ? uri.AbsoluteUri
            : null;
    }

    [GeneratedRegex(@"`(?<code>[^`\n]+)`|\*\*(?<bold>[^*\n]+)\*\*|\*(?<em>[^*\n]+)\*|(?<!\w)_(?<em>[^_\n]+)_(?!\w)|\[(?<label>[^\]\n]+)\]\((?<url>[^)\s]+)\)")]
    private static partial Regex Token();
}
