using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// Signs a HomePort user in to Jellyfin's web page when Jellyfin is behind the built-in gate, without HomePort's session
/// ever reaching Jellyfin's host. It works like the host-only cookie handshake (<see cref="GateHandshake"/>):
/// <list type="number">
/// <item>A browser opens Jellyfin's web page (<c>/web/</c>) with no <c>jellyfin_credentials</c>, or only the one an earlier
/// hand-off set (whose owner may have changed: someone else may have signed in to HomePort since). The gate sets a
/// state cookie on Jellyfin's host and redirects to HomePort's <see cref="PortalPath"/>.</item>
/// <item>On HomePort's host, someone signed in whose sign-in kept Jellyfin credentials
/// (<see cref="JellyfinHandoff.HandoffCookie"/>) gets a one-time code, good for 60 seconds, carrying those credentials
/// encrypted. Anyone else goes back without a code (it's never a reason to sign in to HomePort), and a copy handed over
/// earlier is deleted.</item>
/// <item>On Jellyfin's host, <see cref="CallbackPath"/> redeems the code once, checks the state cookie, sets the
/// host-only <c>jellyfin_credentials</c> for the plugin and returns to the page.</item>
/// </list>
/// The state cookie lives <see cref="RetryAfter"/> and no new hand-off starts while it's there, so a browser makes at
/// most one round trip in that time whatever the outcome. Native apps never start one: only a browser navigating to the
/// web page does.
/// </summary>
internal static class JellyfinHandshake
{
    public const string PortalPath = "/gate/jellyfin";
    public const string CallbackPath = "/.homeport/jellyfin";
    public const string StateCookie = "homeport_jellyfin_state";

    /// <summary>Added to the page's address when the browser kept no state cookie, so that page load doesn't start again.</summary>
    public const string NoRetryParameter = "homeport-sso";

    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(2);

    private const string CodePurpose = "HomePort.Sso.JellyfinCode";

    /// <summary>
    /// Whether this request should start a hand-off: a browser navigating to Jellyfin's web page on its gated host, with
    /// SSO on, no <c>jellyfin_credentials</c> but a handed-over one, no hand-off in the last <see cref="RetryAfter"/>, and nothing that
    /// marks a Jellyfin app (an authorization header, an Android app's web view).
    /// </summary>
    public static bool ShouldStart(HttpContext http, GateRoute route)
    {
        var request = http.Request;
        var headers = request.Headers;
        return route is { JellyfinHost: true, JellyfinSsoEnabled: true, PathPrefix: null } &&
               HttpMethods.IsGet(request.Method) &&
               IsWebPage(request.Path, route.JellyfinBasePath) &&
               IsNavigation(request) &&
               headers.Authorization.Count == 0 &&
               !headers.ContainsKey("X-Emby-Authorization") &&
               !headers.ContainsKey("X-Emby-Token") &&
               !headers.ContainsKey("X-MediaBrowser-Token") &&
               !headers.ContainsKey("X-Requested-With") &&
               !headers.UserAgent.ToString().Contains("; wv)", StringComparison.Ordinal) &&
               !request.Query.ContainsKey(NoRetryParameter) &&
               // Any spelling counts here, so a cookie planted under another case can't make the gate start over and over.
               !request.Cookies.ContainsKey(GateHandshake.CookieName(http, StateCookie)) &&
               !JellyfinHandoff.HasOtherCredentials(http);
    }

    /// <summary>Plain HTTP LAN hosts can omit Fetch Metadata; explicit headers must still describe navigation.</summary>
    private static bool IsNavigation(HttpRequest request)
    {
        var mode = request.Headers["Sec-Fetch-Mode"].ToString();
        var destination = request.Headers["Sec-Fetch-Dest"].ToString();
        if (mode.Length > 0 || destination.Length > 0)
        {
            return (mode.Length == 0 || mode == "navigate") && (destination.Length == 0 || destination is "document" or "iframe");
        }

        return !request.IsHttps && request.Headers.Accept.Any(value => value?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>Answers with the redirect to HomePort's <see cref="PortalPath"/> and sets the state cookie.</summary>
    public static void Start(HttpContext http, GateRoute route)
    {
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var url = $"{SignInLinks.PortalBase(http)}{PortalPath}?app={route.Id.ToString(CultureInfo.InvariantCulture)}&state={state}";
        var returnUrl = GateMiddleware.ReturnUrl(http);
        GatePages.Status(http, StatusCodes.Status302Found);
        http.Response.Headers.Location = returnUrl is null ? url : $"{url}&rd={Uri.EscapeDataString(returnUrl)}";
        http.Response.Cookies.Append(GateHandshake.CookieName(http, StateCookie), state, GateHandshake.Options(http, maxAge: RetryAfter));
    }

    /// <summary>
    /// <c>GET /gate/jellyfin?app=&amp;state=&amp;rd=</c> on HomePort: back to Jellyfin's host, with a code when the caller
    /// is signed in and their sign-in kept Jellyfin credentials. Always to Jellyfin's host on HomePort's scheme and default
    /// port; <c>rd</c> only supplies the path.
    /// </summary>
    public static async Task<IResult> IssueAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var query = http.Request.Query;
        var state = query["state"].ToString();
        if (!int.TryParse(query["app"], NumberStyles.None, CultureInfo.InvariantCulture, out var appId) ||
            http.RequestServices.GetRequiredService<GateConfig>().Find(appId) is not { JellyfinHost: true, JellyfinSsoEnabled: true, PathPrefix: null } route ||
            !GateHandshake.IsState(state) ||
            // Only a page navigation, never an image or script another site embeds.
            http.Request.Headers["Sec-Fetch-Mode"] is [{ } mode] && mode != "navigate" ||
            !Uri.TryCreate(SignInLinks.PortalBase(http), UriKind.Absolute, out var portal))
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "no-store";
        var back = $"{portal.Scheme}://{route.Host}{CallbackPath}?rd={Uri.EscapeDataString(GateHandshake.CallbackPath(route, query["rd"].ToString()))}";
        if (CurrentUser.From(http) is not { IsSignedIn: true, SessionId: { } sessionId } || JellyfinHandoff.Read(http, sessionId, route.Host) is not { } handoff)
        {
            // The state lets Jellyfin's host tell this answer from a link someone else made: then it drops a handed-over copy.
            return Results.Redirect($"{back}&state={state}");
        }

        var (nonce, expires) = await GateHandshake.AddCodeAsync(http, route.Id, sessionId, cancellationToken);
        var code = Protector(http).Protect(JsonSerializer.Serialize(new Code(nonce, route.Id, state, expires.ToUnixTimeSeconds(), handoff.Expires, handoff.Credentials)));
        return Results.Redirect($"{back}&code={Uri.EscapeDataString(code)}");
    }

    /// <summary>
    /// <c>/.homeport/jellyfin?code=&amp;rd=</c> on Jellyfin's host: redeems the code once and sets the credentials, then
    /// returns to the page. Without a valid code it just returns: Jellyfin shows its own sign-in.
    /// </summary>
    public static async Task RedeemAsync(HttpContext http, GateRoute route)
    {
        if (route is not { JellyfinHost: true, JellyfinSsoEnabled: true, PathPrefix: null })
        {
            await GatePages.NotFoundAsync(http);
            return;
        }

        var rd = http.Request.Query["rd"].ToString();
        rd = rd.Length <= 4000 && ReturnUrls.IsLocalPath(rd) ? rd : route.JellyfinBasePath + "/web/";
        var state = GateHandshake.ReadCookie(http, GateHandshake.CookieName(http, StateCookie));
        if (state is null)
        {
            rd = QueryHelpers.AddQueryString(rd, NoRetryParameter, "off");
        }
        else if (!http.Request.Query.ContainsKey("code"))
        {
            // HomePort had nothing for this browser's current sign-in, so a copy handed over earlier isn't theirs any more.
            if (http.Request.Query["state"].ToString() == state)
            {
                JellyfinHandoff.DropHandedOver(http);
            }
        }
        else if (await RedeemCodeAsync(http, route, state) is { } redeemed)
        {
            JellyfinHandoff.SetCredentials(http, redeemed.SessionId, redeemed.Code.Credentials, DateTimeOffset.FromUnixTimeSeconds(redeemed.Code.CredentialsExpire));
        }

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Redirect(rd);
    }

    private static async Task<(string SessionId, Code Code)?> RedeemCodeAsync(HttpContext http, GateRoute route, string state)
    {
        var raw = http.Request.Query["code"].ToString();
        Code? code;
        try
        {
            code = raw.Length is > 0 and <= 4000 ? JsonSerializer.Deserialize<Code>(Protector(http).Unprotect(raw)) : null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            code = null;
        }

        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds();
        if (code is not { Nonce.Length: > 0, Credentials.Length: > 0 } || code.App != route.Id || code.State != state || code.Expires <= now ||
            await GateHandshake.UseCodeAsync(http, code.Nonce, route.Id, http.RequestAborted) is not { } sessionId ||
            await ForwardAuthCaller.FromSessionIdAsync(http, sessionId, null, http.RequestAborted) is null)
        {
            return null;
        }

        return (sessionId, code);
    }

    internal static bool IsWebPage(PathString path, string basePath = "") =>
        path.Value is { } value &&
        (value.Equals(basePath + "/web", StringComparison.OrdinalIgnoreCase) ||
         value.Equals(basePath + "/web/", StringComparison.OrdinalIgnoreCase) ||
         value.Equals(basePath + "/web/index.html", StringComparison.OrdinalIgnoreCase));

    private static IDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(CodePurpose);

    private sealed record Code(string Nonce, int App, string State, long Expires, long CredentialsExpire, string Credentials);
}
