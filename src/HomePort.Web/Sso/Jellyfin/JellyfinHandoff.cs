using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// The cookies behind Jellyfin's hand-off through the built-in gate (docs/sso.md, Jellyfin). Every sign-in that signs
/// someone in to Jellyfin keeps a copy of the credentials on HomePort's own host in <see cref="HandoffCookie"/>:
/// HttpOnly, encrypted and bound to the HomePort session. When Jellyfin sits behind the gate and its web page opens
/// without credentials, <see cref="JellyfinHandshake"/> carries that copy over to Jellyfin's host, where it becomes a
/// host-only <c>jellyfin_credentials</c> for the plugin, with <see cref="BindingCookie"/> next to it naming the session
/// it came from. The gate takes that host-only copy back once its session ends, SSO is off, a newer sign-in put
/// another <c>jellyfin_credentials</c> in the browser, or a later round trip finds the browser's HomePort user has no
/// hand-off any more (someone else signed in there). Any other <c>jellyfin_credentials</c> on Jellyfin's host (the
/// parent-domain one a sign-in writes for Jellyfin's direct route) is left alone: HomePort's own host removes that one
/// at sign-out.
/// </summary>
internal static class JellyfinHandoff
{
    /// <summary>The hand-off older versions wrote on the parent domain; only ever deleted now.</summary>
    public const string LegacyCookie = "homeport_sso_jellyfin";

    /// <summary>On HomePort's host (<c>__Host-</c> over https): this sign-in's Jellyfin credentials, encrypted, bound to the session.</summary>
    public const string HandoffCookie = "homeport_jellyfin_handoff";

    /// <summary>On Jellyfin's host (<c>__Host-</c> over https): which session the host-only <c>jellyfin_credentials</c> came from.</summary>
    public const string BindingCookie = "homeport_jellyfin";

    private const string HandoffPurpose = "HomePort.Sso.JellyfinHandoff.v2";
    private const string BindingPurpose = "HomePort.Sso.JellyfinBinding";
    private const string OursItem = "homeport:jellyfin-ours";
    private const string DropItem = "homeport:jellyfin-drop";

    /// <summary>
    /// The host name of Jellyfin's browser address (<see cref="JellyfinSsoSettings.BrowserUrl"/>) when it's on the port
    /// of <paramref name="apps"/> (<see cref="GateConfig.AppsAt(string?)"/>; the gate serves no other), else null; and whether Jellyfin SSO is on.
    /// </summary>
    public static async Task<(string? Host, bool Enabled, string BasePath)> HostAsync(SettingsStore settings, Uri? apps, CancellationToken cancellationToken)
    {
        var jellyfin = await settings.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        return (HostOf(jellyfin.BrowserUrl, apps), jellyfin.Enabled, BasePath(jellyfin.BrowserUrl));
    }

    internal static string BasePath(string? browserUrl) => Uri.TryCreate(browserUrl, UriKind.Absolute, out var url)
        ? Uri.UnescapeDataString(url.AbsolutePath).TrimEnd('/') : string.Empty;

    internal static bool IsGated(IServiceProvider services, JellyfinSsoSettings settings) =>
        services.GetRequiredService<GateConfig>() is var gate &&
        HostOf(settings.BrowserUrl, gate.AppsAt(services.GetRequiredService<HomePortOptions>().PublicUrl)) is { } host && gate.Match(new HostString(host)) is not null;

    internal static string? HostOf(string? browserUrl, Uri? apps) =>
        Uri.TryCreate(browserUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" &&
        (apps is { IsDefaultPort: false } ? url.Port == apps.Port : url.IsDefaultPort)
            ? GateSettings.NormalizeHostName(url.HostName())
            : null;

    /// <summary>
    /// At sign-in, on HomePort's host: keeps the credentials for a later hand-off to Jellyfin's host (the one its browser
    /// address names now), until the session ends.
    /// </summary>
    public static async Task SetAsync(HttpContext http, string? browserUrl, string credentialsJson, CancellationToken cancellationToken)
    {
        var apps = http.RequestServices.GetRequiredService<GateConfig>().AppsAt(http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http));
        if (CurrentUser.From(http).SessionId is not { } sessionId || HostOf(browserUrl, apps) is not { } host)
        {
            return;
        }

        var expires = await SsoCookies.ExpiresAsync(http, cancellationToken);
        var payload = JsonSerializer.Serialize(new Handoff(sessionId, host, expires.ToUnixTimeSeconds(), credentialsJson));
        http.Response.Cookies.Append(GateHandshake.CookieName(http, HandoffCookie), Protector(http, HandoffPurpose).Protect(payload),
            GateHandshake.Options(http, expires: expires));
    }

    /// <summary>The credentials <paramref name="sessionId"/>'s sign-in kept on HomePort's host for <paramref name="host"/>, or null.</summary>
    public static Handoff? Read(HttpContext http, string sessionId, string host)
    {
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds();
        return GateHandshake.ReadCookie(http, GateHandshake.CookieName(http, HandoffCookie)) is { } raw &&
               Unprotect<Handoff>(http, HandoffPurpose, raw) is { Credentials.Length: > 0 } handoff &&
               handoff.SessionId == sessionId && handoff.Host == host && handoff.Expires > now
            ? handoff
            : null;
    }

    /// <summary>Whether the browser sent HomePort's host a hand-off (this version's or the older parent-domain one).</summary>
    public static bool IsPresent(HttpContext http) =>
        http.Request.Cookies.ContainsKey(LegacyCookie) || http.Request.Cookies.ContainsKey(GateHandshake.CookieName(http, HandoffCookie));

    /// <summary>On HomePort's host: deletes the hand-off the browser sent (at sign-in, sign-out, or when the session is gone).</summary>
    public static void Delete(HttpContext http)
    {
        SsoCookies.DeleteIfPresent(http, LegacyCookie);
        var name = GateHandshake.CookieName(http, HandoffCookie);
        if (http.Request.Cookies.ContainsKey(name))
        {
            http.Response.Cookies.Delete(name, GateHandshake.Options(http));
        }
    }

    /// <summary>
    /// On Jellyfin's gated host, before anything else: decides whether the host-only <c>jellyfin_credentials</c> a
    /// hand-off set has to go. It does when SSO is off, its session ended (signed out, revoked, expired, blocked), the
    /// browser no longer holds it, or it holds another <c>jellyfin_credentials</c> too (a newer sign-in wrote one on the
    /// parent domain). <see cref="Apply"/> then deletes it.
    /// </summary>
    public static async Task CheckAsync(HttpContext http, GateRoute route)
    {
        if (!route.JellyfinHost)
        {
            return;
        }

        var values = CredentialValues(http.Request.Headers.Cookie);
        if (GateHandshake.ReadCookie(http, GateHandshake.CookieName(http, BindingCookie)) is not { } raw)
        {
            // A host-only copy without a binding can only be one an older version's gate set, for a session this one
            // can't check. It goes when the page loads, before the plugin reads it; the host-only deletion leaves a
            // parent-domain copy alone.
            if (values.Count > 0 && HttpMethods.IsGet(http.Request.Method) && JellyfinHandshake.IsWebPage(http.Request.Path, route.JellyfinBasePath))
            {
                http.Items[DropItem] = string.Empty;
            }

            return;
        }

        var binding = Unprotect<Binding>(http, BindingPurpose, raw);
        if (binding is not null)
        {
            http.Items[OursItem] = binding.Hash;
        }

        var keep = binding is not null && route.JellyfinSsoEnabled &&
                   values.Count > 0 && values.All(value => Hash(value) == binding.Hash) &&
                   await ForwardAuthCaller.FromSessionIdAsync(http, binding.SessionId, DateTimeOffset.FromUnixTimeSeconds(binding.Expires), http.RequestAborted) is not null;
        if (!keep)
        {
            http.Items[DropItem] = true;
        }
    }

    /// <summary>
    /// Whether the browser sent Jellyfin's host a <c>jellyfin_credentials</c> other than the one a hand-off set (the
    /// parent-domain one, say). The handed-over copy doesn't count: whether it is still this browser's HomePort user's
    /// can only be checked with a round trip.
    /// </summary>
    public static bool HasOtherCredentials(HttpContext http)
    {
        var ours = http.Items.TryGetValue(OursItem, out var value) ? value as string : null;
        return CredentialValues(http.Request.Headers.Cookie).Any(credentials => Hash(credentials) != ours);
    }

    /// <summary>
    /// The answer must not come from a cache: it carries a hand-off's binding (valid or not), or deletes a Jellyfin
    /// cookie. A cached page would skip the checks above.
    /// </summary>
    public static bool MustRevalidate(HttpContext http) =>
        http.Items.ContainsKey(DropItem) || http.Request.Cookies.ContainsKey(GateHandshake.CookieName(http, BindingCookie));

    /// <summary>
    /// After a round trip that brought nothing back (signed out of HomePort, or another person signed in there without a
    /// Jellyfin hand-off): deletes the handed-over copy and its binding, if the browser has one.
    /// </summary>
    public static void DropHandedOver(HttpContext http)
    {
        var binding = GateHandshake.CookieName(http, BindingCookie);
        if (http.Request.Cookies.ContainsKey(binding))
        {
            http.Response.Cookies.Append(JellyfinSso.CredentialsCookie, string.Empty, Readable(http, DateTimeOffset.UnixEpoch));
            http.Response.Cookies.Delete(binding, GateHandshake.Options(http));
        }
    }

    /// <summary>
    /// On a gated answer: on Jellyfin's host, deletes the host-only copy <see cref="CheckAsync"/> found stale. Every other
    /// gated host never passes <c>jellyfin_credentials</c> to its app (<see cref="Forwards"/>) and deletes a host-only copy
    /// and its binding, which an earlier hand-off left before Jellyfin's address moved (possibly another person's). A
    /// parent-domain copy is never deleted here: it belongs to a Jellyfin the gate doesn't serve, or to the direct route.
    /// </summary>
    public static void Apply(HttpContext http, GateRoute route)
    {
        var hasBinding = http.Request.Cookies.ContainsKey(GateHandshake.CookieName(http, BindingCookie));
        var drop = route.JellyfinHost
            ? http.Items.ContainsKey(DropItem)
            : CredentialValues(http.Request.Headers.Cookie).Count > 0 || hasBinding;
        if (drop)
        {
            http.Response.Cookies.Append(JellyfinSso.CredentialsCookie, string.Empty, Readable(http, DateTimeOffset.UnixEpoch));
            if (hasBinding)
            {
                http.Response.Cookies.Delete(GateHandshake.CookieName(http, BindingCookie), GateHandshake.Options(http));
            }
        }
    }

    /// <summary>After a hand-off, on Jellyfin's host: the plugin's host-only <c>jellyfin_credentials</c> and its binding.</summary>
    public static void SetCredentials(HttpContext http, string sessionId, string credentialsJson, DateTimeOffset expires)
    {
        var binding = JsonSerializer.Serialize(new Binding(sessionId, Hash(credentialsJson), expires.ToUnixTimeSeconds()));
        http.Response.Cookies.Append(JellyfinSso.CredentialsCookie, credentialsJson, Readable(http, expires));
        http.Response.Cookies.Append(GateHandshake.CookieName(http, BindingCookie), Protector(http, BindingPurpose).Protect(binding),
            GateHandshake.Options(http, expires: expires));
    }

    /// <summary>Whether the app behind <paramref name="route"/> may get <c>jellyfin_credentials</c>: only Jellyfin's own host does.</summary>
    public static bool Forwards(GateRoute route) => route.JellyfinHost;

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

    private static string Hash(string credentials) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(credentials)));

    // Script-readable on purpose: the plugin reads it with document.cookie. Host-only: only Jellyfin's host gets it.
    private static CookieOptions Readable(HttpContext http, DateTimeOffset expires) => new()
    {
        Path = "/",
        Expires = expires,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        HttpOnly = false,
    };

    private static IDataProtector Protector(HttpContext http, string purpose) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(purpose);

    private static T? Unprotect<T>(HttpContext http, string purpose, string raw)
        where T : class
    {
        if (raw.Length is 0 or > 4000)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(Protector(http, purpose).Unprotect(raw));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>What a sign-in keeps for the hand-off: its session, Jellyfin's host then, when the session ends (Unix seconds) and the credentials.</summary>
    internal sealed record Handoff(string SessionId, string Host, long Expires, string Credentials);

    private sealed record Binding(string SessionId, string Hash, long Expires);
}
