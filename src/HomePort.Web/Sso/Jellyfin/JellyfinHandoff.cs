using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// The cookies behind Jellyfin's hand-off through the built-in gate (docs/sso.md, Jellyfin). Every sign-in that signs
/// someone in to Jellyfin keeps a copy of the credentials on HomePort's own host in <see cref="HandoffCookie"/>:
/// HttpOnly, encrypted and bound to the HomePort session. When Jellyfin sits behind the gate and its web page opens
/// without credentials, <see cref="JellyfinHandshake"/> carries that copy over to Jellyfin's host, where it becomes a
/// host-only <c>jellyfin_credentials</c> for the plugin, with <see cref="BindingCookie"/> next to it naming the session
/// it came from. The gate takes that host-only copy back once its session ends, SSO is off, or a newer sign-in put
/// another <c>jellyfin_credentials</c> in the browser. Any other <c>jellyfin_credentials</c> on Jellyfin's host (the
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
    private const string DropItem = "homeport:jellyfin-drop";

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

    /// <summary>At sign-in, on HomePort's host: keeps the credentials for a later hand-off, until the session ends.</summary>
    public static async Task SetAsync(HttpContext http, string credentialsJson, CancellationToken cancellationToken)
    {
        if (CurrentUser.From(http).SessionId is not { } sessionId)
        {
            return;
        }

        var expires = await SsoCookies.ExpiresAsync(http, cancellationToken);
        var payload = JsonSerializer.Serialize(new Handoff(sessionId, expires.ToUnixTimeSeconds(), credentialsJson));
        http.Response.Cookies.Append(GateHandshake.CookieName(http, HandoffCookie), Protector(http, HandoffPurpose).Protect(payload),
            GateHandshake.Options(http, expires: expires));
    }

    /// <summary>The credentials <paramref name="sessionId"/>'s sign-in kept on HomePort's host, or null.</summary>
    public static Handoff? Read(HttpContext http, string sessionId)
    {
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds();
        return GateHandshake.ReadCookie(http, GateHandshake.CookieName(http, HandoffCookie)) is { } raw &&
               Unprotect<Handoff>(http, HandoffPurpose, raw) is { Credentials.Length: > 0 } handoff &&
               handoff.SessionId == sessionId && handoff.Expires > now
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
            if (values.Count > 0 && HttpMethods.IsGet(http.Request.Method) && JellyfinHandshake.IsWebPage(http.Request.Path))
            {
                http.Items[DropItem] = string.Empty;
            }

            return;
        }

        var binding = Unprotect<Binding>(http, BindingPurpose, raw);
        var keep = binding is not null && route.JellyfinSsoEnabled &&
                   values.Count > 0 && values.All(value => Hash(value) == binding.Hash) &&
                   await ForwardAuthCaller.FromSessionIdAsync(http, binding.SessionId, DateTimeOffset.FromUnixTimeSeconds(binding.Expires), http.RequestAborted) is not null;
        if (!keep)
        {
            http.Items[DropItem] = binding?.Hash ?? string.Empty;
        }
    }

    /// <summary>Whether the browser still has a <c>jellyfin_credentials</c> on Jellyfin's host once <see cref="Apply"/> has run.</summary>
    public static bool HasCredentials(HttpContext http)
    {
        var values = CredentialValues(http.Request.Headers.Cookie);
        return http.Items.TryGetValue(DropItem, out var dropped) && dropped is string hash
            ? values.Any(value => Hash(value) != hash)
            : values.Count > 0;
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

    /// <summary>What a sign-in keeps for the hand-off: its session, when that ends (Unix seconds) and the credentials.</summary>
    internal sealed record Handoff(string SessionId, long Expires, string Credentials);

    private sealed record Binding(string SessionId, string Hash, long Expires);
}
