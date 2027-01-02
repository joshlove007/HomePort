using System.Text.RegularExpressions;

namespace HomePort.Web.Admin.Audit;

/// <summary>
/// Masks anything in an audit value that looks like a secret before it's shown or exported. Writers must not store
/// secrets in the first place (docs/development.md); this is the second line of defence, so it errs on masking.
/// </summary>
internal static partial class AuditRedaction
{
    public const string Mask = "***";

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // HomePort's own number for a restore, which finds its entry again after a crash: no secret, and no use to a reader.
        text = RestoreNumber().Replace(text, "Restore: ");
        // What the security alerts compare one change by a token with the next by.
        text = Settings.WeakerField.WithoutMarks(text);
        text = UrlCredentials().Replace(text, "://" + Mask + "@");
        text = CookieHeader().Replace(text, match => match.Groups["name"].Value + match.Groups["separator"].Value + Mask);
        // Before the named values: in "Authorization: Bearer <token>" that rule would only take the word "Bearer".
        text = Bearer().Replace(text, match => match.Groups["scheme"].Value + " " + Mask);
        text = NamedValue().Replace(text, match => match.Groups["name"].Value + match.Groups["separator"].Value + Mask);
        text = Jwt().Replace(text, Mask);
        return OpaqueToken().Replace(text, Mask);
    }

    public static bool LooksSecret(string? text) => !string.IsNullOrEmpty(text) && Redact(text) != text;

    // BackupsAdmin.AuditOutcomeAsync
    [GeneratedRegex(@"\ARestore [0-9a-f]{32}: ", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RestoreNumber();

    // https://user:password@host, also with no user name (https://:password@host)
    [GeneratedRegex(@"://[^/\s:@]*:[^/\s@]+@", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex UrlCredentials();

    // Cookie: and Set-Cookie: headers carry several pairs, any of them a session, so everything to the end of the line goes.
    [GeneratedRegex(@"\b(?<name>(?:set-)?cookie)(?<separator>\s*:\s*).*", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CookieHeader();

    // password=..., token: ..., X-Api-Key: ..., ?apikey=...&, {"password":"..."}, Authorization: Basic ...
    // The keyword may end a longer name after a dot, dash, underscore or camelCase hump (ldap.bindPassword, plexToken,
    // client_secret), but not inside a word (monkey=).
    // A quote around the name only counts as a JSON key ("password":), never a lone quote ('Auth': is a tab name).
    // (?(q)") rather than \k<q>: in .NET a backreference to a group that didn't match fails instead of matching nothing.
    // A quoted value (backslash escapes allowed) counts only when no word character follows its closing quote. A quote
    // without such a closing quote (password="a b, key="a"b9) masks the rest of the line, since the value's end is unknown.
    [GeneratedRegex(
        """(?<name>(?<q>")?(?<![\w.\-])(?:[\w.\-]*(?:[._\-]|(?-i:[a-z0-9](?=[A-Z]))))?(?:pass(?:word|wd)?|pwd|secret|client[_-]?secret|(?:access[_-]?|refresh[_-]?|id[_-]?)?token|api[_-]?key|key|auth(?:orization)?|cookie|credentials?)\b(?(q)"))(?<separator>\s*[:=]\s*)(?<value>(?:basic|bearer|digest|negotiate)\s+[^\s,;&]+|"(?:[^"\\]|\\.)*"(?!\w)|'(?:[^'\\]|\\.)*'(?!\w)|["'].*|[^\s,;&]+)""",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NamedValue();

    [GeneratedRegex(@"\b(?<scheme>bearer)\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Jwt();

    // A run of 24+ token characters with both letters and digits: API keys, hex or base64 tokens, GUIDs.
    [GeneratedRegex(
        @"(?<![A-Za-z0-9+/_=-])(?=[A-Za-z0-9+/_=-]*[0-9])(?=[A-Za-z0-9+/_=-]*[A-Za-z])[A-Za-z0-9+/_=-]{24,}",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OpaqueToken();
}
