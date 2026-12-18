using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The host-only cookie handshake (docs/spec/auth-and-sso.md §9 item 10) for apps with <see cref="GatedApp.HostOnlyCookie"/>:
/// instead of reading the portal's shared cookie, the gate sends the browser to HomePort's <c>/gate/handshake</c>, which
/// (signed in) issues a one-time code good for 60 seconds, bound to the app, the session and a state cookie on the app's
/// host. Back on the app's host, <c>/.homeport/handshake</c> redeems it once for a cookie of that host only, tied to the
/// session, so signing out or revoking the session ends it too.
/// </summary>
internal static class GateHandshake
{
    public const string HostCookie = "homeport_gate";
    public const string StateCookie = "homeport_gate_state";

    /// <summary>
    /// Browsers only accept a <c>__Host-</c> cookie from the host itself (Secure, Path=/, no Domain), so a page on a sibling
    /// subdomain can't plant one. Used whenever HomePort's public URL is https; the plain names only over plain http.
    /// </summary>
    public const string SecurePrefix = "__Host-";

    public const string PortalPath = "/gate/handshake";

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromHours(8);
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(5);
    private const int MaxOpenCodesPerSession = 10;

    private const string CodePurpose = "HomePort.Gate.HandshakeCode";
    private const string CookiePurpose = "HomePort.Gate.HostCookie";
    private const string OriginPurpose = "HomePort.Gate.ReturnOrigin";

    /// <summary>
    /// Where the gate sends a browser without a host cookie: HomePort's handshake, with a fresh state that is also set
    /// as a cookie on this host, so only this browser can redeem the code that comes back.
    /// </summary>
    public static string StartUrl(HttpContext http, GateRoute route, string? returnUrl)
    {
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        http.Response.Cookies.Append(CookieName(http, StateCookie), state, Options(http, maxAge: StateLifetime));

        // Where the code comes back to, decided here (the gate's own request) and sealed with the app and this state, so
        // a link someone else built can't point it at another port of the same host.
        var expires = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow() + StateLifetime;
        var origin = Protector(http, OriginPurpose).Protect(string.Join('|', route.Id.ToString(CultureInfo.InvariantCulture), state,
            ReturnOrigin(http), expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        var url = $"{SignInLinks.PortalBase(http)}{PortalPath}?app={route.Id.ToString(CultureInfo.InvariantCulture)}&state={state}&origin={Uri.EscapeDataString(origin)}";
        return returnUrl is null ? url : $"{url}&rd={Uri.EscapeDataString(returnUrl)}";
    }

    /// <summary><c>GET /gate/handshake?app=&amp;state=&amp;rd=</c> on HomePort: issues the code to a signed-in caller.</summary>
    public static async Task<IResult> IssueAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var query = http.Request.Query;
        var config = http.RequestServices.GetRequiredService<GateConfig>();
        var state = query["state"].ToString();
        if (!int.TryParse(query["app"], NumberStyles.None, CultureInfo.InvariantCulture, out var appId) ||
            config.Find(appId) is not { HostOnlyCookie: true } route ||
            state.Length != 43 || !state.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            // Only a page navigation starts a handshake, never an image or script another site embeds.
            http.Request.Headers["Sec-Fetch-Mode"] is [{ } mode] && mode != "navigate" ||
            !Uri.TryCreate(SignInLinks.PortalBase(http), UriKind.Absolute, out var portal))
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "no-store";
        var caller = CurrentUser.From(http);
        if (caller is not { IsSignedIn: true, SessionId: { } sessionId })
        {
            var self = $"{http.Request.PathBase}{http.Request.Path}{http.Request.QueryString}";
            return Results.Redirect($"{AuthSetup.SignInPath}?{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(self)}");
        }

        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        await db.GateHandshakeCodes.Where(c => c.Expires <= now.UtcDateTime).ExecuteDeleteAsync(cancellationToken);
        if (await db.GateHandshakeCodes.CountAsync(c => c.SessionId == sessionId, cancellationToken) >= MaxOpenCodesPerSession)
        {
            await db.GateHandshakeCodes.Where(c => c.SessionId == sessionId).ExecuteDeleteAsync(cancellationToken);
        }

        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var expires = now + CodeLifetime;
        db.GateHandshakeCodes.Add(new GateHandshakeCode { Id = nonce, AppId = route.Id, SessionId = sessionId, Expires = expires.UtcDateTime });
        await db.SaveChangesAsync(cancellationToken);

        var code = Protector(http, CodePurpose).Protect(string.Join('|', nonce, route.Id.ToString(CultureInfo.InvariantCulture), state,
            expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        var origin = CallbackOrigin(http, route, state, query["origin"].ToString(), portal);
        var path = CallbackPath(route, query["rd"].ToString());
        return Results.Redirect($"{origin}{GateMiddleware.HandshakePath}?code={Uri.EscapeDataString(code)}&rd={Uri.EscapeDataString(path)}");
    }

    /// <summary><c>/.homeport/handshake?code=&amp;rd=</c> on the app's host: redeems the code once and sets the host cookie.</summary>
    public static async Task RedeemAsync(HttpContext http, GateRoute route)
    {
        if (!route.HostOnlyCookie)
        {
            await GatePages.NotFoundAsync(http);
            return;
        }

        var cancellationToken = http.RequestAborted;
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var code = http.Request.Query["code"].ToString();
        var parts = Unprotect(http, CodePurpose, code)?.Split('|');
        if (parts is not [var nonce, var app, var state, var exp] ||
            app != route.Id.ToString(CultureInfo.InvariantCulture) ||
            ReadCookie(http, CookieName(http, StateCookie)) is not { } expectedState || state != expectedState ||
            !long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt) || DateTimeOffset.FromUnixTimeSeconds(expiresAt) <= now)
        {
            await GatePages.HandshakeFailedAsync(http);
            return;
        }

        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var sessionId = await db.GateHandshakeCodes.AsNoTracking()
            .Where(c => c.Id == nonce && c.AppId == route.Id)
            .Select(c => c.SessionId)
            .FirstOrDefaultAsync(cancellationToken);
        // Only one request can flip Used; a second redemption of the same code finds nothing to update.
        var redeemed = sessionId is not null && await db.GateHandshakeCodes
            .Where(c => c.Id == nonce && c.AppId == route.Id && !c.Used && c.Expires > now.UtcDateTime)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.Used, true), cancellationToken) == 1;
        var sessionEnds = redeemed
            ? await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => (DateTime?)s.Expires).FirstOrDefaultAsync(cancellationToken)
            : null;
        if (!redeemed || sessionEnds is null || await ForwardAuthCaller.FromSessionIdAsync(http, sessionId!, null, cancellationToken) is null)
        {
            await GatePages.HandshakeFailedAsync(http);
            return;
        }

        var sessionEnd = new DateTimeOffset(DateTime.SpecifyKind(sessionEnds.Value, DateTimeKind.Utc));
        var cookieEnd = now + CookieLifetime < sessionEnd ? now + CookieLifetime : sessionEnd;
        var value = Protector(http, CookiePurpose).Protect(string.Join('|', route.Id.ToString(CultureInfo.InvariantCulture), sessionId,
            cookieEnd.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        http.Response.Cookies.Append(CookieName(http, HostCookie), value, Options(http, expires: cookieEnd));
        http.Response.Cookies.Delete(CookieName(http, StateCookie), Options(http));
        http.Response.Headers.CacheControl = "no-store";
        var rd = http.Request.Query["rd"].ToString();
        http.Response.Redirect(rd.Length <= 4000 && ReturnUrls.IsLocalPath(rd) ? rd : "/");
    }

    /// <summary>Who the host cookie names, if it's valid for this app and its session is still active; else a guest.</summary>
    public static async Task<ForwardAuthIdentity> ReadHostCookieAsync(HttpContext http, GateRoute route, CancellationToken cancellationToken)
    {
        if (ReadCookie(http, CookieName(http, HostCookie)) is not { } cookie ||
            Unprotect(http, CookiePurpose, cookie)?.Split('|') is not [var app, var sessionId, var exp] ||
            app != route.Id.ToString(CultureInfo.InvariantCulture) ||
            !long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt))
        {
            return ForwardAuthIdentity.Guest;
        }

        return await ForwardAuthCaller.FromSessionIdAsync(http, sessionId, DateTimeOffset.FromUnixTimeSeconds(expiresAt), cancellationToken)
               ?? ForwardAuthIdentity.Guest;
    }

    /// <summary>
    /// The app's origin as the browser opened it, from the gate's own request: its host and port, https whenever that
    /// request or HomePort is https (the port is dropped if the scheme had to be raised).
    /// </summary>
    private static string ReturnOrigin(HttpContext http)
    {
        var request = http.Request;
        var portalHttps = SignInLinks.PortalBase(http).StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var scheme = request.IsHttps || portalHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var port = request.Host.Port is { } value && scheme == request.Scheme ? ":" + value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        return $"{scheme}://{GateSettings.NormalizeHostName(request.Host.Host)}{port}";
    }

    /// <summary>
    /// Where the code goes back to: only the origin the gate sealed in <see cref="StartUrl"/> for this app and this state,
    /// still fresh, on the app's host and not downgraded from HomePort's https. Anything else (a link built by hand, a
    /// value for another app or state) gives the app's host on HomePort's scheme and default port.
    /// </summary>
    internal static string CallbackOrigin(HttpContext http, GateRoute route, string state, string? sealedOrigin, Uri portal)
    {
        var fallback = $"{portal.Scheme}://{route.Host}";
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (Unprotect(http, OriginPurpose, sealedOrigin)?.Split('|') is not [var app, var sealedState, var origin, var exp] ||
            app != route.Id.ToString(CultureInfo.InvariantCulture) || sealedState != state ||
            !long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt) || DateTimeOffset.FromUnixTimeSeconds(expiresAt) <= now ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            (portal.Scheme == Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttps) ||
            GateSettings.NormalizeHostName(uri.IdnHost) != route.Host || uri.PathAndQuery != "/")
        {
            return fallback;
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>The path and query of <paramref name="returnUrl"/> when it is on the app's own host, else <c>/</c>. Never its origin.</summary>
    internal static string CallbackPath(GateRoute route, string? returnUrl) =>
        returnUrl is { Length: > 0 and <= 4000 } &&
        !returnUrl.Any(char.IsControl) &&
        Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        GateSettings.NormalizeHostName(uri.IdnHost) == route.Host &&
        ReturnUrls.IsLocalPath(uri.PathAndQuery)
            ? uri.PathAndQuery
            : "/";
    /// <summary>
    /// The value of the cookie named exactly <paramref name="name"/> (case-sensitive), read from the raw <c>Cookie</c>
    /// header. <c>Request.Cookies</c> ignores case and keeps the last duplicate, so a sibling subdomain could plant
    /// <c>__HOST-homeport_gate</c> (some browsers check the prefix case-sensitively) and override the real one. Null when
    /// there is no exact match, or when more than one cookie has the name ignoring case: then nobody can tell which is real.
    /// </summary>
    internal static string? ReadCookie(HttpContext http, string name)
    {
        string? value = null;
        var matches = 0;
        foreach (var header in http.Request.Headers.Cookie)
        {
            foreach (var pair in (header ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = pair.Split('=', 2);
                var cookieName = parts[0].Trim();
                if (!cookieName.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (++matches > 1)
                {
                    return null;
                }

                if (cookieName == name)
                {
                    value = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                }
            }
        }

        return value;
    }

    /// <summary><paramref name="name"/> with the <c>__Host-</c> prefix when HomePort's public URL is https.</summary>
    public static string CookieName(HttpContext http, string name) =>
        UsesSecureNames(http) ? SecurePrefix + name : name;

    private static bool UsesSecureNames(HttpContext http) =>
        http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl?.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true;

    // Host-only (no Domain) and Path=/, as the __Host- prefix requires; Secure whenever the names are prefixed.
    private static CookieOptions Options(HttpContext http, DateTimeOffset? expires = null, TimeSpan? maxAge = null) => new()
    {
        Path = "/",
        HttpOnly = true,
        Secure = UsesSecureNames(http) || http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        Expires = expires,
        MaxAge = maxAge,
    };

    private static IDataProtector Protector(HttpContext http, string purpose) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(purpose);

    private static string? Unprotect(HttpContext http, string purpose, string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2000)
        {
            return null;
        }

        try
        {
            return Protector(http, purpose).Unprotect(value);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
