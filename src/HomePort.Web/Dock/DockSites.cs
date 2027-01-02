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

/// <summary>Whether an app and HomePort are on one site by the spec's own rule (§13.1), and if not, why: <see cref="DockSites.ForDocking"/>.</summary>
internal enum DockSite
{
    Same,

    /// <summary>Browsers take them for two sites.</summary>
    Different,

    /// <summary>One of them, or both, isn't on https.</summary>
    NotHttps,

    /// <summary>An IP address, a single name, a shared name itself or a trailing dot: nothing that's a domain of somebody's own.</summary>
    NoDomain,

    /// <summary>The public suffix list is too old to say yes.</summary>
    Unknown,
}

/// <summary>Where an app may be docked from, and what it shares with HomePort's site (protocol §12.1, §13.1, §13.5).</summary>
internal static class DockSites
{
    // Only for LookedLikeOneSite.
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
    /// of those names). An app on a gated host is checked separately by <see cref="DockGate"/>.
    /// </summary>
    public static Task<string?> RefusalAsync(IServiceProvider services, Uri app, Uri host, CancellationToken cancellationToken)
    {
        return Task.FromResult(IsOwn(services.GetRequiredService<HomePortOptions>(), host, app)
            ? "That's HomePort's own address. A docked app must have an address of its own, such as https://ship.example.com." : null);
    }

    /// <summary>Whether <paramref name="app"/> is on HomePort's own host (<paramref name="host"/>) or one of its other names.</summary>
    internal static bool IsOwn(HomePortOptions options, Uri? host, Uri app)
    {
        var appHost = Gate.GateSettings.NormalizeHostName(app.HostName());
        var ownNames = options.AdditionalHosts.Select(name => Gate.GateSettings.NormalizeHostName(name ?? string.Empty).Trim('[', ']'));
        return (host is not null && appHost == Gate.GateSettings.NormalizeHostName(host.HostName())) || ownNames.Contains(appHost.Trim('[', ']'));
    }

    /// <summary>
    /// Whether a tab that opens <paramref name="url"/> can have been docked there: never one of HomePort's own pages, or an address that
    /// depends on who opens it.
    /// </summary>
    internal static bool CouldDock(HomePortOptions options, string? url) =>
        url?.Contains('{', StringComparison.Ordinal) == false && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var app) && app.Scheme is "http" or "https" &&
        !IsOwn(options, Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var host) ? host : null, app);

    /// <summary>Whether browsers take the two hosts for one site, by the public suffix list. An IP address is only the same site as itself.</summary>
    public static bool SameSite(string a, string b) => PublicSuffixList.Default.SameSite(a, b);

    /// <summary>Schemeful same-site: HTTP and HTTPS never share a browser site, even on sibling hosts. The port doesn't matter.</summary>
    public static bool SameSite(Uri a, Uri b) => a.Scheme == b.Scheme && SameSite(a.HostName(), b.HostName());

    /// <summary>
    /// The spec's rule (§13.1), stricter than what browsers do and the same as SHIP's. Only for asking an Admin before
    /// docking and for the hint on a docked tab: what a docked tab can do goes by <see cref="SameSite(Uri, Uri)"/>, so
    /// nothing stops working because the list got old.
    /// </summary>
    public static DockSite ForDocking(Uri app, Uri host, DateOnly? listDate, DateOnly today)
    {
        if (!SameSite(app, host))
        {
            return DockSite.Different;
        }

        if (app.Scheme != Uri.UriSchemeHttps)
        {
            return DockSite.NotHttps;
        }

        return PublicSuffixList.Default.RegistrableDomain(app.HostName()) is not { } domain || domain.EndsWith('.') ? DockSite.NoDomain
            : PublicSuffixList.AgeOf(listDate, today) == PublicSuffixListAge.Outdated ? DockSite.Unknown
            : DockSite.Same;
    }

    /// <summary>What an Admin reads about the list's age (§13.1), or null while it's current.</summary>
    public static string? ListWarning(DateOnly? listDate, DateOnly today) => PublicSuffixList.AgeOf(listDate, today) switch
    {
        PublicSuffixListAge.Old => "HomePort's list of shared domain names is getting old. Updating HomePort brings a new one.",
        PublicSuffixListAge.Outdated => "HomePort's list of shared domain names is out of date, so HomePort asks before docking an app. Docked apps go on working. Updating HomePort brings a new list.",
        _ => null,
    };

    /// <summary>
    /// What HomePort took for one site before it had the public suffix list: the same last two labels, or three under a
    /// well-known two-level suffix. Only so that what an Admin set up then goes on (gated docking, the cookie domain);
    /// never for anything new.
    /// </summary>
    internal static bool LookedLikeOneSite(string a, string b)
    {
        a = a.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        b = b.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        return IPAddress.TryParse(a, out _) || IPAddress.TryParse(b, out _) ? a == b : Site(a) == Site(b);

        static string Site(string host)
        {
            var labels = host.Split('.');
            var take = labels.Length >= 3 && TwoLevelSuffixes.Contains(string.Join('.', labels[^2..])) ? 3 : 2;
            return string.Join('.', labels.Length <= take ? labels : labels[^take..]);
        }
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
