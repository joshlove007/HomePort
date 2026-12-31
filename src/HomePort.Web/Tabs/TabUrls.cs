using HomePort.Web.Hosting;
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
            http.Request.Authority(),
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

        if (Authority(url) is not { } authority)
        {
            return false;
        }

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

    /// <summary>What <see cref="SiteOf"/> says when the site depends on who opens the address, or can't be told.</summary>
    public const string AnySite = "?";

    /// <summary>
    /// The site <paramref name="url"/> leads to as a browser reads it, such as <c>https://app.example.com</c> or
    /// <c>http://192.168.1.5:8080</c>; null when it stays on HomePort's own address, <see cref="AnySite"/> when a variable is
    /// in the host part, or it isn't a plain host.
    /// </summary>
    public static string? SiteOf(string? url)
    {
        url = url?.Trim().Replace('\\', '/') ?? string.Empty;
        if (Authority(url) is not { } authority)
        {
            // "/{group}" becomes "//somewhere.example" for a group with that name.
            return url.StartsWith('{') || url.StartsWith("/{", StringComparison.Ordinal) ? AnySite : null;
        }

        // Without a scheme it takes the one of the page it's on.
        var scheme = url.StartsWith('/') ? null : url[..url.IndexOf(':', StringComparison.Ordinal)].ToLowerInvariant();
        return scheme is null || authority.IndexOfAny(['{', '}', '%', '@']) >= 0 || TabSites.IsReadTwoWays(authority) ||
               !Uri.TryCreate($"{scheme}://{authority}", UriKind.Absolute, out var site) || HostOf(site) is not { Length: > 0 } host
            ? AnySite
            : string.Create(CultureInfo.InvariantCulture, $"{scheme}://{(site.HostNameType == UriHostNameType.IPv6 ? $"[{host}]" : host.ToLowerInvariant())}{(site.IsDefaultPort ? "" : $":{site.Port}")}");
    }

    // Null for a name that can't be written in ASCII; .NET throws for some and gives others back as they are.
    private static string? HostOf(Uri site)
    {
        try
        {
            return Ascii.IsValid(site.IdnHost) ? site.IdnHost.TrimEnd('.') : null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <summary>The part of <paramref name="url"/> that names the host, with a user name and port, or null when it names none.</summary>
    public static string? Authority(string? url)
    {
        url = url?.Trim().Replace('\\', '/') ?? string.Empty;
        // Browsers take https:\\host, https:/host and //host as naming the host.
        var scheme = SchemeAndSlashes().Match(url);
        return scheme.Success ? url[scheme.Length..].Split('/', '?', '#')[0] : null;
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
