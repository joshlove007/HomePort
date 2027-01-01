using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Trakt;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Homepage.Widgets.Trakt;

/// <summary>
/// <c>GET /api/v2/oauth/trakt</c> (docs/spec/api/index.md, "oauth"): links a Trakt account with OAuth's authorization
/// code flow. Without a <c>code</c> it sends the admin's browser to Trakt's authorize page, with a one-time
/// <c>state</c> kept in a short-lived, protected, HttpOnly cookie bound to that admin; Trakt sends the browser back here
/// with the code, which HomePort swaps (with the client secret, server to server) for the account's tokens and stores
/// in <see cref="SecretStore"/>. Then it goes back to the Trakt settings page with <c>?trakt=linked</c> (or what went
/// wrong). Admins only, signed in with a session: it sets the credential the server uses for everyone's card. The
/// settings page's Connect button starts it, with a ticket for that Admin that works once (<see cref="StartPath"/>).
/// </summary>
internal static partial class TraktOAuth
{
    public const string RoutePath = "oauth/trakt";

    public const string CookieName = "homeport_trakt_link";

    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(10);

    private const string Purpose = "HomePort.Trakt.Link";

    /// <summary>Marks the start route reached through the redirect to the public URL, so it never redirects twice.</summary>
    private const string OnPublicMarker = "onpublic";

    private static int _warnedHost;

    /// <summary>The redirect URI to register in the Trakt app: <c>&lt;HomePort&gt;/api/v2/oauth/trakt</c>.</summary>
    public static string RedirectUri(string baseUrl) => baseUrl.TrimEnd('/') + "/api/v2/" + RoutePath;

    /// <summary>HomePort's base URL ending in <c>/</c>: the configured public URL, else the one this request came in on.</summary>
    public static string BaseUrl(HttpContext http) =>
        http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http) is { Length: > 0 } publicUrl && !string.IsNullOrWhiteSpace(publicUrl)
            ? publicUrl.Trim().TrimEnd('/') + "/"
            : $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}/";

    /// <summary>Where Connect goes, from the site's root. For the Admin rather than the session: it may continue on the public host, where they have another one.</summary>
    public static string StartPath(IMemoryCache cache, int adminId) =>
        QueryHelpers.AddQueryString("api/v2/" + RoutePath, OidcLinkTickets.Parameter, OidcLinkTickets.Issue(cache, TicketOwner(adminId), stamp: string.Empty, TraktWidget.TypeId));

    private static string TicketOwner(int adminId) => string.Create(CultureInfo.InvariantCulture, $"user:{adminId}");

    public static void Map(RouteGroupBuilder api) =>
        // Admins only, checked in the handler: a guest on the public host is sent to sign in there rather than refused.
        api.MapGet("/" + RoutePath, (Delegate)HandleAsync).WithWidgetErrors(TraktWidget.TypeId);

    internal static async Task<IResult> HandleAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var caller = CurrentUser.From(http);
        var query = http.Request.Query;
        if (!caller.IsSignedIn && !CompatSession.IsApiKey(http) && string.IsNullOrEmpty(query["code"]) && string.IsNullOrEmpty(query["error"]) &&
            (query.ContainsKey(OnPublicMarker) || IsPublicHost(http)) && SignInHere(http) is { } signIn)
        {
            // The session cookie is host-only: an admin signed in on another host has none here yet.
            return Results.Redirect(signIn);
        }

        if (!caller.IsSignedIn || caller.GroupId != GroupLevels.Admin)
        {
            // An API key can't follow a browser through Trakt's pages.
            return OrganizrResponse.NotAuthorized();
        }

        if (!string.IsNullOrEmpty(query["error"]) || !string.IsNullOrEmpty(query["code"]))
        {
            return Back(http, await CompleteAsync(http, caller));
        }

        if (OnPublicHost(http) is { } start)
        {
            return Results.Redirect(start);
        }

        var saved = await TraktFeed.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        var clientId = saved.Settings.ClientId.Trim();
        if (!TraktClient.IsUsable(clientId) || string.IsNullOrEmpty(saved.ClientSecret))
        {
            return Back(http, "setup");
        }

        if (caller.Id is not { } adminId ||
            !OidcLinkTickets.Take(http.RequestServices.GetRequiredService<IMemoryCache>(), query[OidcLinkTickets.Parameter], TicketOwner(adminId), TraktWidget.TypeId))
        {
            return Back(http, "expired");
        }

        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var redirectUri = RedirectUri(BaseUrl(http));
        http.RequestServices.GetRequiredService<TraktLinkStates>().Issue(state);
        FlowCookies.Append(http, CookieName, Protector(http).Protect($"{caller.Id}\n{state}\n{redirectUri}", LinkLifetime), CookieOptions(http));
        return Results.Redirect(QueryHelpers.AddQueryString(TraktClient.AuthorizeUrl, new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["state"] = state,
        }));
    }

    /// <summary>Trakt's redirect back: checks the state, swaps the code and stores the tokens. Returns the outcome word for the page.</summary>
    private static async Task<string> CompleteAsync(HttpContext http, CurrentUser caller)
    {
        var services = http.RequestServices;
        var link = TakeLink(http);
        var state = http.Request.Query["state"].ToString();
        if (link is null || link.Value.UserId != caller.Id ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(link.Value.State), Encoding.UTF8.GetBytes(state)) ||
            !services.GetRequiredService<TraktLinkStates>().TryConsume(link.Value.State))
        {
            // The cookie alone can be sent again; the server's record of the state is what makes it single-use.
            return "expired";
        }

        var code = http.Request.Query["code"].ToString();
        if (!string.IsNullOrEmpty(http.Request.Query["error"]) || code.Length is 0 or > 512)
        {
            return "denied";
        }

        var saved = await TraktFeed.ReadSavedAsync(services, http.RequestAborted);
        if (string.IsNullOrEmpty(saved.ClientSecret))
        {
            return "setup";
        }

        TraktTokenAnswer answer;
        try
        {
            answer = await services.GetRequiredService<IntegrationClients>().Create<TraktClient>(TraktFeed.ClientName, TraktFeed.Server)
                .ExchangeCodeAsync(saved.Settings.ClientId.Trim(), saved.ClientSecret, code, link.Value.RedirectUri, http.RequestAborted);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            LogExchangeFailed(Logger(http), exception.GetType().Name);
            return "unreachable";
        }

        if (answer.Tokens is not { } tokens)
        {
            LogExchangeFailed(Logger(http), ((int)answer.Status).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return answer.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "refused" : "unreachable";
        }

        var time = services.GetRequiredService<TimeProvider>();
        var current = await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), caller, time.GetUtcNow().UtcDateTime, http.RequestAborted);
        if (current is not { GroupId: GroupLevels.Admin })
        {
            return "expired";
        }

        var refused = await services.GetRequiredService<TraktTokenKeeper>().StoreAsync(tokens, null, link.Value.RedirectUri, http.RequestAborted, async db =>
        {
            AdminAudit.Add(db, current, time, "homepage.update", "Trakt account linked");
            await db.SaveChangesAsync(http.RequestAborted);
        });
        return refused is null ? "linked" : "expired";
    }

    /// <summary>
    /// This route on HomePort's public URL, when the request came in on another host; null when it's the same host or
    /// there's no public URL. Trakt sends the browser back to the public URL, and the state cookie is host-only, so the
    /// link has to start there. Only ever the configured address, never one the request names. At most once: a proxy that
    /// doesn't pass the public host on (or isn't trusted to) makes every request look like another host, so a request
    /// that already came through this redirect (<see cref="OnPublicMarker"/>) carries on where it is, with a warning.
    /// </summary>
    private static string? OnPublicHost(HttpContext http)
    {
        var publicUrl = http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http);
        if (string.IsNullOrWhiteSpace(publicUrl) || !Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var portal))
        {
            return null;
        }

        if (IsPublicHost(http, portal))
        {
            return null;
        }

        // Already redirected once and still not on the public host: the proxy hides it, so carry on here.
        if (http.Request.Query.ContainsKey(OnPublicMarker))
        {
            if (Interlocked.Exchange(ref _warnedHost, 1) == 0)
            {
                LogHostNotPublic(Logger(http));
            }

            return null;
        }

        return WithTicket(http, RedirectUri(BaseUrl(http)) + "?" + OnPublicMarker + "=1");
    }

    /// <summary>Whether the request came in on the public URL's host (false when there's no public URL).</summary>
    private static bool IsPublicHost(HttpContext http) =>
        http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http) is { } publicUrl &&
        Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var portal) && IsPublicHost(http, portal);

    /// <summary>
    /// Cookies are kept per host name, whatever the port or scheme, so only the name counts (and a proxy that doesn't
    /// forward the scheme can't cause a loop).
    /// </summary>
    private static bool IsPublicHost(HttpContext http, Uri portal)
    {
        var host = http.Request.HostName();
        return string.Equals(host, portal.HostName(), StringComparison.OrdinalIgnoreCase) || string.Equals(host, portal.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static string WithTicket(HttpContext http, string url) =>
        http.Request.Query[OidcLinkTickets.Parameter].ToString() is { Length: > 0 } ticket ? QueryHelpers.AddQueryString(url, OidcLinkTickets.Parameter, ticket) : url;

    /// <summary>The sign-in page on this host, coming back to this route afterwards; null if that path isn't a local one.</summary>
    private static string? SignInHere(HttpContext http)
    {
        var back = WithTicket(http, $"{http.Request.PathBase}/api/v2/{RoutePath}");
        return ReturnUrls.IsLocalPath(back)
            ? $"{http.Request.PathBase}{AuthSetup.SignInPath}?{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(back)}"
            : null;
    }

    /// <summary>The pending link from the cookie, which is deleted: each one is used once.</summary>
    private static (int UserId, string State, string RedirectUri)? TakeLink(HttpContext http)
    {
        var cookie = FlowCookies.Read(http, CookieName);
        FlowCookies.Delete(http, CookieName, CookieOptions(http));
        if (string.IsNullOrEmpty(cookie))
        {
            return null;
        }

        try
        {
            var parts = Protector(http).Unprotect(cookie).Split('\n');
            return parts.Length == 3 && int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var userId)
                ? (userId, parts[1], parts[2])
                : null;
        }
        catch (CryptographicException)
        {
            // Expired, from another install or tampered with.
            return null;
        }
    }

    private static ITimeLimitedDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).ToTimeLimitedDataProtector();

    private static CookieOptions CookieOptions(HttpContext http) => new()
    {
        HttpOnly = true,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        Path = $"{http.Request.PathBase}/api/v2/{RoutePath}",
        MaxAge = LinkLifetime,
        IsEssential = true,
    };

    /// <summary>Back to the settings page, saying how it went (a fixed word, never Trakt's text).</summary>
    private static IResult Back(HttpContext http, string outcome) =>
        Results.Redirect($"{http.Request.PathBase}{TraktWidget.SettingsPagePath}?trakt={outcome}");

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TraktOAuth));

    [LoggerMessage(Level = LogLevel.Warning, Message = "A Trakt link started on HomePort's public URL still arrived on another host name; check that the reverse proxy passes the public host on and is in TrustedProxyNetworks. Linking carries on where the request arrived.")]
    private static partial void LogHostNotPublic(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Trakt didn't give tokens for the code ({Reason}).")]
    private static partial void LogExchangeFailed(ILogger logger, string reason);
}
