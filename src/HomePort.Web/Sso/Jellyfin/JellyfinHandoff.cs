using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// Keeps the Jellyfin token off the parent domain when Jellyfin is an app behind the built-in gate (docs/sso.md, Jellyfin).
/// The HomePort SSO plugin reads <c>jellyfin_credentials</c> with <c>document.cookie</c> on Jellyfin's host, so that
/// cookie has to stay script-readable; written on the parent domain, every sibling app's scripts (or an XSS in any of
/// them) could read it too. Instead HomePort writes <see cref="Cookie"/>: HttpOnly, encrypted, bound to the HomePort
/// session and naming Jellyfin's host. The gate, on that host only, turns it into a host-only
/// <c>jellyfin_credentials</c> (<see cref="Apply"/>), and removes that cookie again once the session is gone. The gate
/// never passes <see cref="Cookie"/> to any app.
/// </summary>
internal static class JellyfinHandoff
{
    public const string Cookie = "homeport_sso_jellyfin";

    private const string Purpose = "HomePort.Sso.JellyfinHandoff.v1";

    /// <summary>
    /// The host name of Jellyfin's browser address (<see cref="JellyfinSsoSettings.BrowserUrl"/>) when it's on the default
    /// port (the gate serves no other), else null; and whether Jellyfin SSO is on.
    /// </summary>
    public static async Task<(string? Host, bool Enabled)> HostAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        var jellyfin = await settings.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        return (HostOf(jellyfin.BrowserUrl), jellyfin.Enabled);
    }

    internal static string? HostOf(string? browserUrl) =>
        Uri.TryCreate(browserUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.IsDefaultPort
            ? GateSettings.NormalizeHostName(url.IdnHost)
            : null;

    /// <summary>
    /// Where sign-in may put Jellyfin's session, from the gate's current routes: <see cref="HandoffTarget.Handoff"/> (the
    /// encrypted hand-off for <c>Host</c>) when the gate serves Jellyfin's browser address and has read the same settings;
    /// <see cref="HandoffTarget.Skip"/> when that host is gated but the gate's view differs (SSO turned off or the address
    /// changed during the sign-in, or a port the gate doesn't serve), so nothing is written; and
    /// <see cref="HandoffTarget.ParentDomain"/> only when the host isn't gated at all. A gated host never gets the
    /// readable parent-domain cookie.
    /// </summary>
    public static (HandoffTarget Target, string? Host) Target(HttpContext http, JellyfinSsoSettings settings)
    {
        if (!Uri.TryCreate(settings.BrowserUrl, UriKind.Absolute, out var url) ||
            http.RequestServices.GetRequiredService<GateConfig>().Match(new HostString(url.IdnHost)) is not { } route)
        {
            return (HandoffTarget.ParentDomain, null);
        }

        return url.IsDefaultPort && route is { JellyfinHost: true, JellyfinSsoEnabled: true }
            ? (HandoffTarget.Handoff, route.Host)
            : (HandoffTarget.Skip, route.Host);
    }

    /// <summary>Writes the hand-off for the caller's (new) session at sign-in.</summary>
    public static async Task SetAsync(HttpContext http, string host, string credentialsJson, CancellationToken cancellationToken)
    {
        var sessionId = CurrentUser.From(http).SessionId ?? throw new InvalidOperationException("Jellyfin's hand-off needs a session.");
        var expires = await SsoCookies.ExpiresAsync(http, cancellationToken);
        var payload = JsonSerializer.Serialize(new Payload(sessionId, host, expires.ToUnixTimeSeconds(), credentialsJson));
        await SsoCookies.SetAsync(http, Cookie, Protector(http).Protect(payload), scriptReadable: false, cancellationToken);
    }

    /// <summary>
    /// On a gated answer: on Jellyfin's host, with SSO on, for the session the hand-off was made for, makes sure the
    /// browser holds exactly that <c>jellyfin_credentials</c>, host-only (a parent-domain copy is deleted, it would shadow
    /// this one). On Jellyfin's host without a valid hand-off (signed out, another session, SSO turned off), deletes
    /// <c>jellyfin_credentials</c> so the plugin drops the session it handed over. On every other gated host a
    /// host-only copy is one an earlier hand-off left (Jellyfin's address moved since), possibly another person's, so it
    /// is deleted too (<see cref="Forwards"/> keeps it from the app); a parent-domain copy there belongs to a Jellyfin the
    /// gate doesn't serve and stays.
    /// </summary>
    public static void Apply(HttpContext http, GateRoute route, string? sessionId)
    {
        var request = http.Request;
        var present = CredentialValues(request.Headers.Cookie);
        if (!route.JellyfinHost)
        {
            if (present.Count > 0)
            {
                http.Response.Cookies.Append(JellyfinSso.CredentialsCookie, string.Empty, HostOnly(http, DateTimeOffset.UnixEpoch));
            }

            return;
        }

        var handoff = request.Cookies.TryGetValue(Cookie, out var raw) && !string.IsNullOrEmpty(raw) ? Read(http, raw) : null;
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds();
        var valid = handoff?.Host == route.Host && route.JellyfinSsoEnabled &&
                    sessionId is not null && handoff!.SessionId == sessionId && handoff.Expires > now;
        if (valid)
        {
            if (present is [var only] && only == handoff!.Credentials)
            {
                return;
            }

            DeleteParentCopy(http);
            http.Response.Cookies.Append(JellyfinSso.CredentialsCookie, handoff!.Credentials, HostOnly(http, DateTimeOffset.FromUnixTimeSeconds(handoff.Expires)));
        }
        else if (present.Count > 0)
        {
            DeleteParentCopy(http);
            http.Response.Cookies.Append(JellyfinSso.CredentialsCookie, string.Empty, HostOnly(http, DateTimeOffset.UnixEpoch));
        }
    }

    /// <summary>Whether the app behind <paramref name="route"/> may get <c>jellyfin_credentials</c>: only Jellyfin's own host does.</summary>
    public static bool Forwards(GateRoute route) => route.JellyfinHost;

    private static Payload? Read(HttpContext http, string raw)
    {
        try
        {
            return JsonSerializer.Deserialize<Payload>(Protector(http).Unprotect(raw)) is { SessionId.Length: > 0, Host.Length: > 0, Credentials.Length: > 0 } payload ? payload : null;
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Every <c>jellyfin_credentials</c> the browser sent (a host-only and a parent-domain copy both arrive), decoded.</summary>
    private static List<string> CredentialValues(IEnumerable<string?> cookieHeaders)
    {
        var values = new List<string>();
        foreach (var header in cookieHeaders)
        {
            foreach (var pair in (header ?? string.Empty).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (pair.Split('=', 2) is [var name, var value] && name.Trim() == JellyfinSso.CredentialsCookie)
                {
                    values.Add(Uri.UnescapeDataString(value.Trim()));
                }
            }
        }

        return values;
    }

    /// <summary>Deletes the parent-domain copy an older sign-in (or a Jellyfin that wasn't gated then) left.</summary>
    private static void DeleteParentCopy(HttpContext http)
    {
        if (http.RequestServices.GetRequiredService<HomePortOptions>().CookieDomain is { Length: > 0 } domain && !string.IsNullOrWhiteSpace(domain))
        {
            var options = HostOnly(http, DateTimeOffset.UnixEpoch);
            options.Domain = domain.Trim();
            http.Response.Cookies.Append(JellyfinSso.CredentialsCookie, string.Empty, options);
        }
    }

    // Script-readable on purpose: the plugin reads it with document.cookie. Only this host gets it.
    private static CookieOptions HostOnly(HttpContext http, DateTimeOffset expires) => new()
    {
        Path = "/",
        Expires = expires,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        HttpOnly = false,
    };

    private static IDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);

    private sealed record Payload(string SessionId, string Host, long Expires, string Credentials);
}

/// <summary>Where a sign-in puts Jellyfin's session (<see cref="JellyfinHandoff.Target"/>).</summary>
internal enum HandoffTarget
{
    /// <summary>Jellyfin isn't behind the gate: the readable cookie on the parent domain, as before.</summary>
    ParentDomain,

    /// <summary>The encrypted hand-off, turned into a host-only cookie by the gate on Jellyfin's host.</summary>
    Handoff,

    /// <summary>Jellyfin's host is gated but the gate's settings don't match this sign-in's: nothing is written.</summary>
    Skip,
}
