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
    /// HomePort's own host or one of its other names (<c>HomePort__AdditionalHosts</c>) on any port (a same-origin frame
    /// could lift its own sandbox, cookies aren't kept apart by port, and the gate serves its path-mode apps on every one
    /// of those names), and never an app HomePort's gate serves (HomePort would sit in its traffic, protocol §2.3).
    /// </summary>
    public static async Task<string?> RefusalAsync(IServiceProvider services, Uri app, Uri host, CancellationToken cancellationToken)
    {
        var appHost = Gate.GateSettings.NormalizeHostName(app.IdnHost);
        var ownNames = services.GetRequiredService<HomePortOptions>().AdditionalHosts.Select(name => Gate.GateSettings.NormalizeHostName(name ?? string.Empty).Trim('[', ']'));
        if (appHost == Gate.GateSettings.NormalizeHostName(host.IdnHost) || ownNames.Contains(appHost.Trim('[', ']')))
        {
            return "That's HomePort's own address. A docked app must have an address of its own, such as https://ship.example.com.";
        }

        var db = services.GetRequiredService<HomePortDb>();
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

    /// <summary>Schemeful same-site: HTTP and HTTPS never share a browser site, even on sibling hosts.</summary>
    public static bool SameSite(Uri a, Uri b) => a.Scheme == b.Scheme && SameSite(a.IdnHost, b.IdnHost);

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
        else if (await OlderSharedCopiesAsync(services, signin.OrganizrCookieHostOnlySince, cancellationToken))
        {
            // Kept on HomePort's host now, but the copies browsers got before still go to every host under the domain.
            cookies.Add(new("organizr_token_…", "HomePort's Organizr-compatible sign-in, from sessions made before it was kept on HomePort's host, until they end", SignIn: true));
        }

        var jellyfin = await settings.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        if (jellyfin.Enabled)
        {
            cookies.Add(new(JellyfinSso.CredentialsCookie, JellyfinHandoff.IsGated(services, jellyfin)
                ? "people's Jellyfin sign-in, shared for direct access; the gate's hand-off itself is host-only"
                : "people's Jellyfin sign-in", SignIn: false));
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

    /// <summary>Whether a session from before <paramref name="since"/> (any, when it isn't known) is still running.</summary>
    private static async Task<bool> OlderSharedCopiesAsync(IServiceProvider services, DateTime? since, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var before = since ?? DateTime.MaxValue;
        return await services.GetRequiredService<HomePortDb>().Sessions.AnyAsync(s => !s.Revoked && s.Expires > now && s.Created < before, cancellationToken);
    }

    /// <summary>Whether a cookie set for <paramref name="domain"/> (<c>.example.com</c>) is sent to <paramref name="host"/>.</summary>
    internal static bool Covers(string? domain, string host) => Gate.Proxy.AppAddresses.CookieReaches(domain, host.ToLowerInvariant());
}
