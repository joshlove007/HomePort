using System.Net;
using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Plex;
using HomePort.Web.Sso.Seerr;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Dock;

/// <summary>A cookie of HomePort's that the app's host would receive. <see cref="SignIn"/>: it signs someone in to HomePort.</summary>
internal sealed record ReachingCookie(string Name, string What, bool SignIn);

/// <summary>Where an app may be docked from, and what it shares with HomePort's site (protocol §12.1, §13.1, §13.5).</summary>
internal static class DockSites
{
    // Suffixes under which a registrable domain has three labels (the heuristic in protocol §13.1, not the full list).
    private static readonly HashSet<string> TwoLevelSuffixes =
    [
        "co.uk", "org.uk", "me.uk", "ac.uk", "gov.uk", "ltd.uk", "plc.uk", "net.uk",
        "com.au", "net.au", "org.au", "edu.au", "gov.au", "id.au", "asn.au",
        "co.nz", "net.nz", "org.nz", "co.jp", "ne.jp", "or.jp", "ac.jp", "co.kr", "or.kr",
        "com.br", "net.br", "org.br", "co.za", "org.za", "co.in", "net.in", "org.in", "firm.in",
        "com.cn", "net.cn", "org.cn", "com.mx", "com.ar", "com.tr", "com.sg", "com.hk", "com.tw", "co.il", "co.id",
    ];

    /// <summary>
    /// Why an app on <paramref name="app"/> can't be docked into HomePort on <paramref name="host"/>, or null: never
    /// HomePort's own host on any port (a same-origin frame could lift its own sandbox, and cookies aren't kept apart by
    /// port), and never an app HomePort's gate serves (HomePort would sit in its traffic, protocol §2.3).
    /// </summary>
    public static async Task<string?> RefusalAsync(HomePortDb db, Uri app, Uri host, CancellationToken cancellationToken)
    {
        var appHost = Gate.GateSettings.NormalizeHostName(app.IdnHost);
        if (appHost == Gate.GateSettings.NormalizeHostName(host.IdnHost))
        {
            return "That's HomePort's own address. A docked app must have an address of its own, such as https://ship.example.com.";
        }

        var hosts = await db.GatedApps.AsNoTracking().Where(a => a.PathPrefix == null).Select(a => a.Host).ToListAsync(cancellationToken);
        return hosts.Any(gated => Gate.GateSettings.NormalizeHostName(gated) == appHost)
            ? "HomePort's gate serves this app, so HomePort would see everything it shows. Dock apps are loaded straight from their own address: take it off the gate first."
            : null;
    }

    /// <summary>
    /// Whether <paramref name="a"/> and <paramref name="b"/> look like the same site: the same last two DNS labels, or
    /// three under a well-known two-level suffix (<c>co.uk</c>). An IP address is only the same site as itself.
    /// </summary>
    public static bool SameSite(string a, string b)
    {
        a = a.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        b = b.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(a, out _) || IPAddress.TryParse(b, out _))
        {
            return a == b;
        }

        return Site(a) == Site(b);
    }

    /// <summary>The registrable domain the heuristic picks for <paramref name="host"/>.</summary>
    internal static string Site(string host)
    {
        var labels = host.Split('.');
        var take = labels.Length >= 3 && TwoLevelSuffixes.Contains(string.Join('.', labels[^2..])) ? 3 : 2;
        return string.Join('.', labels.Length <= take ? labels : labels[^take..]);
    }

    /// <summary>
    /// HomePort's cookies that a browser would also send to <paramref name="appHost"/>: anything on
    /// <c>HomePort__CookieDomain</c> when that domain covers the app's host. Empty when the app is outside it.
    /// </summary>
    public static async Task<IReadOnlyList<ReachingCookie>> ReachingCookiesAsync(IServiceProvider services, string appHost, CancellationToken cancellationToken)
    {
        var domain = services.GetRequiredService<HomePortOptions>().CookieDomain;
        if (!Covers(domain, appHost))
        {
            return [];
        }

        var cookies = new List<ReachingCookie>();
        var session = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(Auth.AuthSetup.Scheme).Cookie;
        if (Covers(session.Domain, appHost))
        {
            cookies.Add(new(session.Name ?? Auth.AuthSetup.CookieName, "your HomePort sign-in", SignIn: true));
        }

        var settings = services.GetRequiredService<SettingsStore>();
        var signin = await settings.GetAsync<Auth.SigninSettings>(Auth.SigninSettings.Section, cancellationToken);
        if (!signin.OrganizrCookieHostOnly)
        {
            // Even when only forward auth accepts it, it signs people in to whatever that gate guards.
            cookies.Add(new("organizr_token_…", signin.OrganizrCookieOnlyForForwardAuth(services.GetRequiredService<HomePortOptions>())
                ? "HomePort's Organizr-compatible sign-in, which forward-auth gates accept"
                : "HomePort's Organizr-compatible sign-in, which HomePort itself and forward-auth gates accept", SignIn: true));
        }

        if ((await settings.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken)).Enabled)
        {
            cookies.Add(new(JellyfinSso.CredentialsCookie, "people's Jellyfin sign-in", SignIn: false));
        }

        if ((await settings.GetAsync<PlexSsoSettings>(PlexSsoSettings.Section, cancellationToken)).Enabled)
        {
            cookies.Add(new(PlexSso.TokenCookie, "people's Plex token", SignIn: false));
        }

        if ((await settings.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken)).Enabled)
        {
            cookies.Add(new(SeerrSso.SessionCookie, "people's Seerr sign-in", SignIn: false));
        }

        return cookies;
    }

    /// <summary>Whether a cookie set for <paramref name="domain"/> (<c>.example.com</c>) is sent to <paramref name="host"/>.</summary>
    internal static bool Covers(string? domain, string host) =>
        domain?.Trim().TrimStart('.').ToLowerInvariant() is { Length: > 0 } parent &&
        host.ToLowerInvariant() is var name && (name == parent || name.EndsWith("." + parent, StringComparison.Ordinal));
}
