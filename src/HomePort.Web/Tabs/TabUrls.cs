using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HomePort.Web.Tabs;

/// <summary>The caller's values for the tab URL variables.</summary>
internal sealed record TabUrlContext(string Domain, string Username, string Email, string GroupName, int GroupId, string Komga)
{
    /// <summary>The values for the caller of <paramref name="http"/>, given their user row (null for guests) and group name.</summary>
    public static TabUrlContext For(HttpContext http, Data.User? user, string? groupName)
    {
        var caller = Auth.CurrentUser.From(http);
        return new TabUrlContext(
            http.Request.Host.Value ?? string.Empty,
            user?.Username ?? caller.Username ?? string.Empty,
            user?.Email ?? string.Empty,
            groupName ?? string.Empty,
            caller.GroupId,
            http.Request.Cookies[PortalMenu.KomgaCookie] ?? string.Empty);
    }
}

/// <summary>Tab URLs as shown to the caller. Variables: docs/spec/api/tabs.md "URL variables".</summary>
internal static partial class TabUrls
{
    /// <summary>
    /// Replaces <c>{domain}</c>, <c>{username}</c>, <c>{username_lower}</c>, <c>{email}</c>, <c>{group}</c>,
    /// <c>{group_id}</c> and <c>{komga}</c>. Values go in as they are, like Organizr, except that
    /// <c>{username_lower}</c> really is lowercased here (Organizr leaves it as typed).
    /// </summary>
    public static string? Substitute(string? url, TabUrlContext caller)
    {
        if (string.IsNullOrEmpty(url) || !url.Contains('{', StringComparison.Ordinal))
        {
            return url;
        }

        return url
            .Replace("{domain}", caller.Domain, StringComparison.Ordinal)
            .Replace("{username_lower}", caller.Username.ToLowerInvariant(), StringComparison.Ordinal)
            .Replace("{username}", caller.Username, StringComparison.Ordinal)
            .Replace("{email}", caller.Email, StringComparison.Ordinal)
            .Replace("{group_id}", caller.GroupId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{group}", caller.GroupName, StringComparison.Ordinal)
            .Replace("{komga}", caller.Komga, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether a browser showing <paramref name="url"/> could end up on <paramref name="host"/> for some viewer: variables
    /// in the host part stand for anything, and an address whose host can't be told could be anywhere.
    /// </summary>
    public static bool CouldOpen(string? url, string host)
    {
        url = url?.Trim().Replace('\\', '/') ?? string.Empty;
        if (url.StartsWith('{'))
        {
            return true;
        }

        // Browsers take https:\\host, https:/host and //host as naming the host.
        var scheme = SchemeAndSlashes().Match(url);
        if (!scheme.Success)
        {
            return false;
        }

        var authority = url[scheme.Length..].Split('/', '?', '#')[0];
        // Around a user name or port, with an address as its value, or in an international name, a variable can put the
        // host anywhere.
        if (authority.Contains('{', StringComparison.Ordinal) &&
            (authority.Contains('@') || authority.Contains(':') || authority.Contains("{email}", StringComparison.Ordinal) || !Ascii.IsValid(authority)))
        {
            return true;
        }

        authority = authority[(authority.LastIndexOf('@') + 1)..];
        // Strip the port, keeping an IPv6 literal's colons.
        authority = authority.StartsWith('[') ? authority[..(authority.IndexOf(']', StringComparison.Ordinal) + 1)] : authority.Split(':')[0];
        if (authority.Contains('%', StringComparison.Ordinal))
        {
            return true;
        }

        if (!authority.Contains('{', StringComparison.Ordinal))
        {
            return !Uri.TryCreate("http://" + authority, UriKind.Absolute, out var opened) || !opened.HasValidHost() ||
                   opened.HostName().TrimEnd('.').Equals(host, StringComparison.OrdinalIgnoreCase);
        }

        var pattern = "^" + string.Join(".*", Variable().Split(authority.TrimEnd('.')).Select(Regex.Escape)) + "$";
        return Regex.IsMatch(host, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    [GeneratedRegex(@"^(?:https?:/*|//+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SchemeAndSlashes();

    [GeneratedRegex(@"\{[a-z_]+\}")]
    private static partial Regex Variable();

    /// <summary>
    /// Whether <paramref name="url"/> is an address to save on a tab: http(s) with a valid host name, or a path on this
    /// site (<c>/app</c>). Anything else a browser would look for under HomePort's own address, and show HomePort again.
    /// Variables may stand for any part of it but the start.
    /// </summary>
    public static bool IsAddress(string url)
    {
        url = Variable().Replace(url.Trim(), "x");
        if (Safe(url) is null)
        {
            return false;
        }

        // Browsers read /\ as // too.
        var absolute = url.StartsWith("//", StringComparison.Ordinal) || url.StartsWith("/\\", StringComparison.Ordinal) ? "https://" + url[2..] : url;
        return absolute.StartsWith('/') ||
               (SchemeAndHost().IsMatch(absolute) && Uri.TryCreate(absolute, UriKind.Absolute, out var parsed) && parsed.HasValidHost());
    }

    /// <summary>Whether <paramref name="url"/> is a path in HomePort's API. The portal checks full addresses, on the host it's opened on (<see cref="PortalMenu"/>).</summary>
    public static bool IsApiPath(string url) =>
        Auth.ReturnUrls.OpensOwnApi(new DefaultHttpContext().Request, null, Variable().Replace(url, "x"));

    [GeneratedRegex(@"^https?://[^/?#\s]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SchemeAndHost();

    /// <summary>
    /// The URL if a browser may be sent there: http(s) or relative. Anything else (<c>javascript:</c>, <c>data:</c>,
    /// control characters) gives null, so a bad tab is left out instead of becoming a script link.
    /// </summary>
    public static string? Safe(string? url)
    {
        url = url?.Trim();
        if (string.IsNullOrEmpty(url) || url.Any(char.IsControl))
        {
            return null;
        }

        // A scheme is whatever comes before the first ':' as long as no '/', '?' or '#' came first.
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        var firstDelimiter = url.IndexOfAny(['/', '?', '#']);
        if (colon < 0 || (firstDelimiter >= 0 && firstDelimiter < colon))
        {
            return url;
        }

        var scheme = url[..colon];
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            ? url
            : null;
    }
}
