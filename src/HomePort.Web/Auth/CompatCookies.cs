using HomePort.Web.Hosting;

namespace HomePort.Web.Auth;

/// <summary>
/// Cookies other software reads (the compat session token, SSO cookies). By default they are host-only, like the
/// HomePort session cookie. Only when <see cref="HomePortOptions.CookieDomain"/> is set (for example <c>.example.com</c>)
/// is each written twice, on that domain and on the request's host as docs/spec/auth-and-sso.md §4.1 describes, so
/// apps on sibling subdomains see it. Sharing cookies with every app under a domain is a deliberate choice
/// (auth-and-sso.md §9 item 10), so HomePort never derives the domain on its own; <see cref="SuggestCookieDomain"/>
/// only proposes a value for the admin.
/// </summary>
internal static class CompatCookies
{
    private static readonly HashSet<string> DynamicDnsSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ddns.net", "ddnsking.com", "3utilities.com", "bounceme.net", "freedynamicdns.net", "freedynamicdns.org", "gotdns.ch",
        "hopto.org", "myddns.me", "myds.me", "myftp.biz", "myftp.org", "myvnc.com", "noip.com", "onthewifi.com",
        "redirectme.net", "serveblog.net", "servecounterstrike.com", "serveftp.com", "servegame.com", "servehalflife.com",
        "servehttp.com", "serveirc.com", "serveminecraft.net", "servemp3.com", "servepics.com", "servequake.com", "sytes.net",
        "viewdns.net", "webhop.me", "zapto.org",
    };

    /// <summary>
    /// Sets <paramref name="name"/> (on the cookie domain and the host when one is configured, or only host-only with
    /// <paramref name="hostOnly"/>). HttpOnly unless <paramref name="scriptReadable"/>. Not at an address on trial
    /// (<see cref="Address.AddressSnapshot.IsOnTrial"/>): the apps keep the old address's cookies until it's confirmed.
    /// </summary>
    public static void Append(HttpContext http, string name, string value, DateTimeOffset expires, bool scriptReadable = false, bool hostOnly = false)
    {
        if (http.RequestServices.GetRequiredService<HomePortOptions>().Address.IsOnTrial(http))
        {
            return;
        }

        ExpireFormer(http, name);
        foreach (var domain in hostOnly ? [null] : Domains(http))
        {
            http.Response.Cookies.Append(name, value, Options(http, domain, expires, scriptReadable));
        }
    }

    /// <summary>
    /// Deletes <paramref name="name"/> wherever <see cref="Append"/> puts it; with <paramref name="alsoHostOnly"/> also
    /// the host-only copy <c>hostOnly</c> writes when a cookie domain is configured.
    /// </summary>
    public static void Delete(HttpContext http, string name, bool alsoHostOnly = false)
    {
        ExpireFormer(http, name);
        var past = DateTimeOffset.UnixEpoch;
        var domains = Domains(http);
        foreach (var domain in alsoHostOnly && !domains.Contains(null) ? [.. domains, null] : domains)
        {
            http.Response.Cookies.Append(name, string.Empty, Options(http, domain, past, scriptReadable: false));
        }
    }

    // Copies on a cookie domain used before (Admin > Address and network), where the browser takes one from this host.
    private static void ExpireFormer(HttpContext http, string name)
    {
        foreach (var domain in http.RequestServices.GetRequiredService<HomePortOptions>().Address.FormerCookieDomains)
        {
            if (Gate.Proxy.AppAddresses.CookieReaches(domain, http.Request.HostName().ToLowerInvariant()))
            {
                http.Response.Cookies.Append(name, string.Empty, Options(http, domain, DateTimeOffset.UnixEpoch, scriptReadable: false));
            }
        }
    }

    /// <summary>A dynamic DNS provider's domain, where strangers have names too.</summary>
    internal static bool IsSharedSuffix(string domain) => DynamicDnsSuffixes.Contains(domain);

    /// <summary>
    /// The parent domain Organizr would use for <paramref name="host"/> (docs/spec/auth-and-sso.md §4.1, with a leading
    /// dot), or null when there is none (IP address, single label). A suggestion for <c>HomePort__CookieDomain</c> on
    /// the settings page; never applied automatically.
    /// </summary>
    public static string? SuggestCookieDomain(string host)
    {
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        var labels = host.Split('.');
        var dots = labels.Length - 1;
        switch (dots)
        {
            case 0:
                return null;
            case 1:
                return "." + host;
            case 2:
                if (labels[0] == "www")
                {
                    return "." + labels[1] + "." + labels[2];
                }

                return labels[1] == "co" || DynamicDnsSuffixes.Contains(labels[1] + "." + labels[2])
                    ? "." + host
                    : "." + labels[1] + "." + labels[2];
            default:
                if (char.IsAsciiDigit(host[0]))
                {
                    return null;
                }

                // Organizr keeps at most three labels after the first, or four when labels 3-4 are a dynamic DNS name.
                return DynamicDnsSuffixes.Contains(labels[2] + "." + labels[3])
                    ? "." + string.Join('.', labels[..4])
                    : "." + string.Join('.', labels[1..4]);
        }
    }

    /// <summary>
    /// <see cref="SuggestCookieDomain"/>, but only when the browser would actually accept it for <paramref name="host"/>:
    /// the host is that domain or under it, and it's more than a single label. Organizr's rule keeps at most three labels
    /// after the first, which for longer host names gives a domain the host isn't in; then there's no suggestion.
    /// </summary>
    public static string? UsableCookieDomainSuggestion(string host)
    {
        if (SuggestCookieDomain(host) is not { } suggestion)
        {
            return null;
        }

        var domain = suggestion.TrimStart('.');
        var name = host.Trim().TrimEnd('.').ToLowerInvariant();
        return domain.Contains('.', StringComparison.Ordinal) && !PublicSuffixList.Default.IsSuffix(domain) && (name == domain || name.EndsWith("." + domain, StringComparison.Ordinal))
            ? suggestion
            : null;
    }

    /// <summary>The domains to write to: the configured cookie domain and the host, or one host-only cookie when none is configured.</summary>
    internal static IReadOnlyList<string?> Domains(HttpContext http)
    {
        var host = http.Request.HostName();
        var configured = http.RequestServices.GetRequiredService<HomePortOptions>().CookieDomain;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return [null];
        }

        var parent = configured.Trim();
        // An address can't carry a Domain attribute; its copy is host-only.
        string? hostDomain = System.Net.IPAddress.TryParse(host, out _) ? null : host;
        return string.Equals(parent.TrimStart('.'), host, StringComparison.OrdinalIgnoreCase) ? [parent] : [parent, hostDomain];
    }

    private static CookieOptions Options(HttpContext http, string? domain, DateTimeOffset expires, bool scriptReadable)
    {
        var https = http.Request.IsHttps;
        return new CookieOptions
        {
            Domain = domain,
            Path = "/",
            Expires = expires,
            // Cross-site (SameSite=None) only works over https; over http Lax still reaches sibling subdomains.
            SameSite = https ? SameSiteMode.None : SameSiteMode.Lax,
            Secure = https,
            // HomePort's own deliberate hardening: HttpOnly over http too.
            HttpOnly = !scriptReadable,
        };
    }
}
