using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HomePort.Web.Dock;

/// <summary>The Dock protocol's shared value rules: paths (§9), tokens and text (§6). dock-host.js has the same rules.</summary>
internal static partial class DockRules
{
    public const int PathLimit = 2048;

    /// <summary>
    /// <paramref name="path"/> checked against the app's <paramref name="origin"/> (protocol §9): the resolved path and
    /// query, without the fragment, or null when it fails any rule.
    /// </summary>
    public static string? Path(string? path, string origin)
    {
        if (path is null || path.Length is 0 or > PathLimit || path[0] != '/' || (path.Length > 1 && path[1] is '/' or '\\'))
        {
            return null;
        }

        if (path.Any(c => c <= ' ' || c == '\u007f' || c == '\\'))
        {
            return null;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var root) || !Uri.TryCreate(root, path, out var resolved) ||
            Origin(resolved) != Origin(root) || resolved.AbsolutePath.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        return resolved.AbsolutePath + resolved.Query;
    }

    /// <summary>
    /// <paramref name="url"/> on a docked app for opening outside its tab: with <c>dock_standalone=1</c>, so an app that
    /// sends direct visits back to its tab leaves this one alone (protocol §9.1). dock-host.js has the same.
    /// </summary>
    public static string Standalone(string url)
    {
        var fragment = url.IndexOf('#', StringComparison.Ordinal);
        var address = fragment < 0 ? url : url[..fragment];
        var query = address.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0 && address[(query + 1)..].Split('&').Contains(StandaloneParameter, StringComparer.Ordinal))
        {
            return url;
        }

        return $"{address}{(query < 0 ? '?' : '&')}{StandaloneParameter}{(fragment < 0 ? null : url[fragment..])}";
    }

    private const string StandaloneParameter = "dock_standalone=1";

    /// <summary><c>scheme://host[:port]</c>, lowercase, default port left out (the form origins are compared in).</summary>
    public static string Origin(Uri uri) => Hosting.SecurityHeaders.Origin(uri);

    public static bool IsToken(string? value) => value is not null && Token().IsMatch(value);

    /// <summary>
    /// Text as the protocol cleans it (§6): tab, LF and CR become a space; other control characters, bidi overrides and
    /// isolates and zero-width characters are removed; whitespace collapses and is trimmed. Null when nothing is left or
    /// it's longer than <paramref name="limit"/> characters.
    /// </summary>
    public static string? Text(string? value, int limit)
    {
        if (value is null)
        {
            return null;
        }

        var cleaned = new StringBuilder(value.Length);
        var space = false;
        foreach (var c in value)
        {
            if (Removed(c))
            {
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                space = cleaned.Length > 0;
                continue;
            }

            if (space)
            {
                cleaned.Append(' ');
                space = false;
            }

            cleaned.Append(c);
        }

        var text = cleaned.ToString();
        return text.Length == 0 || Length(text) > limit ? null : text;
    }

    /// <summary>Characters, counted as the JSON Schema and JavaScript's <c>[...text]</c> count them (code points).</summary>
    public static int Length(string text) => text.EnumerateRunes().Count();

    private static bool Removed(char c) =>
        c is (<= '\u001f' and not ('\t' or '\n' or '\r')) or (>= '\u007f' and <= '\u009f') or (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069')
            or (>= '\u200b' and <= '\u200f') or '\ufeff';

    /// <summary>Space-separated tokens, in order, without repeats or anything that isn't a token.</summary>
    public static List<string> Tokens(string? list) =>
        [.. (list ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(IsToken).Distinct(StringComparer.Ordinal)];

    public static string Join(IEnumerable<string> tokens) => string.Join(' ', tokens);

    public static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex Token();
}
