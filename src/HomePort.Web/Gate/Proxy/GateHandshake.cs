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
    public const string DockReturnParameter = "dock";

    /// <summary>The sign-in page's query parameter naming the app a session loops on.</summary>
    public const string LoopParameter = "loop";

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromHours(8);
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(5);
    private const int MaxOpenCodesPerSession = 10;

    private const string CodePurpose = "HomePort.Gate.HandshakeCode";
    private const string CookiePurpose = "HomePort.Gate.HostCookie";

    /// <summary>
    /// Where the gate sends a browser without a host cookie: HomePort's handshake, with a fresh state that is also set
    /// as a cookie on this host, so only this browser can redeem the code that comes back.
    /// </summary>
    public static string StartUrl(HttpContext http, GateRoute route, string? returnUrl)
    {
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        http.Response.Cookies.Append(CookieName(http, StateCookie), state, Options(http, maxAge: StateLifetime));

        var url = $"{SignInLinks.PortalBase(http)}{PortalPath}?app={route.Id.ToString(CultureInfo.InvariantCulture)}&state={state}";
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
            !IsState(state) ||
            // Only a page navigation starts a handshake, never an image or script another site embeds.
            http.Request.Headers["Sec-Fetch-Mode"] is [{ } mode] && mode != "navigate")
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

        var dock = query[DockReturnParameter].ToString();
        var dockReturn = dock.Length is > 0 and <= 4000 && ReturnUrls.IsLocalPath(dock) ? dock : null;
        // Another round won't help a loop, so the sign-in page says so instead.
        return Results.Redirect(await CallbackUrlAsync(http, route, sessionId, state, query["rd"].ToString(), dockReturn, cancellationToken) ?? SignInLoopUrl(route));
    }

    /// <summary>
    /// A fresh code for this session and state, as the address on the app's host that redeems it; null when this session
    /// loops on the app (<see cref="GateSignInLoops"/>).
    /// </summary>
    internal static async Task<string?> CallbackUrlAsync(HttpContext http, GateRoute route, string sessionId, string state, string? returnUrl,
        string? dockReturn, CancellationToken cancellationToken)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        // Back for another code within a minute of redeeming one: the host cookie didn't stick on the app's host.
        if (await db.GateHandshakeCodes.AnyAsync(c => c.SessionId == sessionId && c.AppId == route.Id && c.Used && c.Expires > now.UtcDateTime, cancellationToken) &&
            http.RequestServices.GetRequiredService<GateSignInLoops>().Note(route.Id, sessionId))
        {
            return null;
        }

        var (nonce, expires) = await AddCodeAsync(http, route.Id, sessionId, cancellationToken);
        var code = Protector(http, CodePurpose).Protect(string.Join('|', nonce, route.Id.ToString(CultureInfo.InvariantCulture), state,
            expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        // rd only supplies the path.
        var origin = AppOrigin(http, route.Host);
        var path = CallbackPath(route, returnUrl);
        var dockQuery = dockReturn is null ? string.Empty : $"&{DockReturnParameter}={Uri.EscapeDataString(dockReturn)}";
        return $"{origin}{GateMiddleware.HandshakePath}?code={Uri.EscapeDataString(code)}&rd={Uri.EscapeDataString(path)}{dockQuery}";
    }

    /// <summary>
    /// Where people reach an app on <paramref name="host"/>: on the scheme of HomePort's saved public address, and its port or
    /// the standard one (<see cref="GateConfig.AppsAt(string?)"/>). Never a port from a link or a Host header, which could send a code to another service
    /// on the same host (cookies aren't port-scoped).
    /// </summary>
    internal static string AppOrigin(HttpContext http, string host) =>
        http.RequestServices.GetRequiredService<GateConfig>().AppsAt(http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http)) is { } apps
            ? BarApps.OriginFor(host, apps)
            : $"{http.Request.Scheme}://{host}";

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

        var sessionId = await UseCodeAsync(http, nonce, route.Id, cancellationToken);
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var sessionEnds = sessionId is not null
            ? await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => (DateTime?)s.Expires).FirstOrDefaultAsync(cancellationToken)
            : null;
        if (sessionId is null || sessionEnds is null || await ForwardAuthCaller.FromSessionIdAsync(http, sessionId, null, cancellationToken) is null)
        {
            await GatePages.HandshakeFailedAsync(http);
            return;
        }

        var sessionEnd = new DateTimeOffset(DateTime.SpecifyKind(sessionEnds.Value, DateTimeKind.Utc));
        var cookieEnd = now + CookieLifetime < sessionEnd ? now + CookieLifetime : sessionEnd;
        // The host is part of it: an app moved to another name (the tab editor can) leaves no cookie behind that would let
        // whatever answers at the old name in.
        // Over plain http it says so: it may have been read on the network, so it opens nothing under the https name.
        var value = Protector(http, CookiePurpose).Protect(string.Join('|', route.Id.ToString(CultureInfo.InvariantCulture), route.Host, sessionId,
            cookieEnd.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)) + (UsesSecureNames(http) ? string.Empty : "|http"));
        http.Response.Cookies.Append(CookieName(http, HostCookie), value, Options(http, expires: cookieEnd));
        http.Response.Cookies.Delete(CookieName(http, StateCookie), Options(http));
        http.Response.Headers.CacheControl = "no-store";
        var rd = http.Request.Query["rd"].ToString();
        var dock = http.Request.Query[DockReturnParameter].ToString();
        if (dock.Length is > 0 and <= 4000 && ReturnUrls.IsLocalPath(dock))
        {
            http.Response.Redirect(SignInLinks.PortalBase(http) + dock);
            return;
        }
        http.Response.Redirect(rd.Length <= 4000 && ReturnUrls.IsLocalPath(rd) ? rd : "/");
    }

    /// <summary>Who the host cookie names, if it's valid for this app at this host and its session is still active; else a guest.</summary>
    public static async Task<ForwardAuthIdentity> ReadHostCookieAsync(HttpContext http, GateRoute route, CancellationToken cancellationToken)
    {
        if (ReadCookie(http, CookieName(http, HostCookie)) is not { } cookie ||
            Unprotect(http, CookiePurpose, cookie)?.Split('|') is not [var app, var host, var sessionId, var exp, .. var plain] ||
            (plain.Length > 0 && UsesSecureNames(http)) ||
            app != route.Id.ToString(CultureInfo.InvariantCulture) || host != route.Host ||
            !long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt))
        {
            return ForwardAuthIdentity.Guest;
        }

        return await ForwardAuthCaller.FromSessionIdAsync(http, sessionId, DateTimeOffset.FromUnixTimeSeconds(expiresAt), cancellationToken)
               ?? ForwardAuthIdentity.Guest;
    }

    /// <summary>The sign-in page's card for a session that loops on <paramref name="route"/> (<see cref="GateSignInLoops"/>).</summary>
    public static string SignInLoopUrl(GateRoute route) =>
        $"{AuthSetup.SignInPath}?{LoopParameter}={route.Id.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The path and query of <paramref name="returnUrl"/> when it is on the app's own host, else <c>/</c>. Never its origin.</summary>
    internal static string CallbackPath(GateRoute route, string? returnUrl) =>
        returnUrl is { Length: > 0 and <= 4000 } &&
        !returnUrl.Any(char.IsControl) &&
        Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        GateSettings.NormalizeHostName(uri.HostName()) == route.Host &&
        ReturnUrls.IsLocalPath(uri.PathAndQuery)
            ? uri.PathAndQuery
            : "/";

    /// <summary>A state as <see cref="StartUrl"/> makes it: 32 random bytes, base64url.</summary>
    internal static bool IsState(string state) =>
        state.Length == 43 && state.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// Stores a fresh one-time code for <paramref name="appId"/> and the session (dropping expired ones, and all of this
    /// session's when it has too many open), good for <see cref="CodeLifetime"/>. Returns its nonce and when it expires.
    /// </summary>
    internal static async Task<(string Nonce, DateTimeOffset Expires)> AddCodeAsync(HttpContext http, int appId, string sessionId, CancellationToken cancellationToken)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        await db.GateHandshakeCodes.Where(c => c.Expires <= now.UtcDateTime).ExecuteDeleteAsync(cancellationToken);
        if (await db.GateHandshakeCodes.CountAsync(c => c.SessionId == sessionId, cancellationToken) >= MaxOpenCodesPerSession)
        {
            await db.GateHandshakeCodes.Where(c => c.SessionId == sessionId).ExecuteDeleteAsync(cancellationToken);
        }

        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var expires = now + CodeLifetime;
        db.GateHandshakeCodes.Add(new GateHandshakeCode { Id = nonce, AppId = appId, SessionId = sessionId, Expires = expires.UtcDateTime });
        await db.SaveChangesAsync(cancellationToken);
        return (nonce, expires);
    }

    /// <summary>Marks the code used and returns its session, or null when it is unknown, for another app, expired or already used.</summary>
    internal static async Task<string?> UseCodeAsync(HttpContext http, string nonce, int appId, CancellationToken cancellationToken)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var sessionId = await db.GateHandshakeCodes.AsNoTracking()
            .Where(c => c.Id == nonce && c.AppId == appId)
            .Select(c => c.SessionId)
            .FirstOrDefaultAsync(cancellationToken);
        // Only one request can flip Used; a second redemption of the same code finds nothing to update.
        var used = sessionId is not null && await db.GateHandshakeCodes
            .Where(c => c.Id == nonce && c.AppId == appId && !c.Used && c.Expires > now.UtcDateTime)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.Used, true), cancellationToken) == 1;
        return used ? sessionId : null;
    }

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

    /// <summary><paramref name="name"/> with the <c>__Host-</c> prefix when HomePort's public URL is https (while a change waits, the one this request belongs to).</summary>
    public static string CookieName(HttpContext http, string name) =>
        UsesSecureNames(http) ? SecurePrefix + name : name;

    private static bool UsesSecureNames(HttpContext http) =>
        HomePort.Web.Address.AddressSnapshot.IsHttps(http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http));

    // Host-only (no Domain) and Path=/, as the __Host- prefix requires; Secure whenever the names are prefixed.
    internal static CookieOptions Options(HttpContext http, DateTimeOffset? expires = null, TimeSpan? maxAge = null) => new()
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
