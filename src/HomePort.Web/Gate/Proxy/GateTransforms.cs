using HomePort.Web.Auth;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// What the gate changes on the way to and from an app, for every gate route: drops HomePort's own credential cookies and any
/// identity headers the browser sent (always), names the allowed user in <c>Remote-User</c>, <c>Remote-Email</c>,
/// <c>Remote-Groups</c> and <c>Remote-Name</c> (the display name; encoded like forward auth) unless the app's "send who's
/// signed in" switch is off, passes the real client address, keeps gated responses out of
/// shared caches and makes caches keep a guest's open-path answers apart from signed-in browsers' (<c>Vary: Cookie,
/// Sec-Fetch-Site</c>).
/// On the way back it also drops <c>Set-Cookie</c> fields for HomePort's credential cookies (always) and applies the app's
/// "Showing inside HomePort" settings (<see cref="GateFramingRewrite"/>). The app's own header rules
/// (<see cref="GateHeaderRules"/>) come after all of that, and can't name anything it depends on.
/// <c>X-Forwarded-For/-Proto/-Host</c> come from YARP's own transform (set, never appended).
/// </summary>
internal sealed partial class GateTransforms : ITransformProvider
{
    // Headers apps behind proxies commonly trust for identity; whatever the browser sent is dropped.
    private static readonly string[] IdentityHeaderPrefixes = ["Remote-", "X-Remote-", "X-HomePort-", "X-Organizr-", "X-Auth-Request-"];

    private static readonly HashSet<string> DroppedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Forwarded-User", "X-Forwarded-Email", "X-Forwarded-Groups", "X-Forwarded-Preferred-Username", "X-WebAuth-User",
        // Only HomePort decides who the client is; UseForwardedHeaders leaves the originals in X-Original-*.
        "Forwarded", "X-Real-IP", "X-Original-For", "X-Original-Proto", "X-Original-Host",
    };

    public void ValidateRoute(TransformRouteValidationContext context)
    {
    }

    public void ValidateCluster(TransformClusterValidationContext context)
    {
    }

    public void Apply(TransformBuilderContext context)
    {
        if (context.Route.Metadata?.ContainsKey(GateConfig.AppIdMetadata) != true)
        {
            return;
        }

        context.AddRequestTransform(TransformRequestAsync);
        context.AddResponseTransform(TransformResponseAsync);
        // The HomePort bar; last, because it may write the body (and with it the headers).
        context.AddRequestTransform(BarInjection.TransformRequestAsync);
        context.AddResponseTransform(BarInjection.TransformResponseAsync);
    }

    /// <summary>
    /// A request header the app never gets: an identity header (above), or any name with an underscore. CGI and WSGI turn
    /// both <c>Remote-User</c> and <c>Remote_User</c> into <c>HTTP_REMOTE_USER</c>, so underscores would sneak a spoofed
    /// identity past the hyphen names (nginx drops them by default for the same reason).
    /// </summary>
    internal static bool IsDropped(string name) =>
        name.Contains('_', StringComparison.Ordinal) ||
        DroppedHeaders.Contains(name) ||
        IdentityHeaderPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static async ValueTask TransformRequestAsync(RequestTransformContext context)
    {
        GatePaths.KeepEncodedSlashes(context);
        var http = context.HttpContext;
        var headers = context.ProxyRequest.Headers;
        foreach (var name in http.Request.Headers.Keys)
        {
            if (IsDropped(name))
            {
                headers.Remove(name);
            }
        }

        if (Https.EdgeRequests.ForApps(http) is { } client)
        {
            headers.TryAddWithoutValidation("X-Real-IP", client.ToString());
            if (http.Connection.RemoteIpAddress is null)
            {
                // YARP's own transform had no address to send.
                headers.Remove("X-Forwarded-For");
                headers.TryAddWithoutValidation("X-Forwarded-For", client.ToString());
            }
        }

        headers.Remove(HeaderNames.Cookie);
        var route = GateMiddleware.Route(http);
        var antiforgery = http.RequestServices.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name;
        var onlyNamed = route?.ForwardCookies == Data.GateCookieForwarding.OnlyNamed ? route.CookieAllowList : null;
        var jellyfin = route is not null && Sso.Jellyfin.JellyfinHandoff.Forwards(route);
        if (KeptCookies(http.Request.Headers.Cookie, route?.PassPortalCookies == true, antiforgery, onlyNamed, jellyfin) is { Length: > 0 } cookies)
        {
            headers.TryAddWithoutValidation(HeaderNames.Cookie, cookies);
        }

        var gated = route is not null && (route.Framing == Data.GateFraming.AppOrHomePort ? await LeavesFramingAsync(http, route)
            : route.Framing == Data.GateFraming.AppDecides && GateValidators.HasGateTag(headers) && await Dock.DockGate.PairingAsync(http, route) is not null);
        if (!gated)
        {
            GateValidators.CleanRequest(headers, route?.ValidatorTag, http.Request.Method);
        }

        if (GateMiddleware.Identity(http) is { } identity && route is { SendIdentityHeaders: true })
        {
            headers.TryAddWithoutValidation("Remote-User", ForwardAuthEndpoints.HeaderValue(identity.Username));
            headers.TryAddWithoutValidation("Remote-Email", ForwardAuthEndpoints.HeaderValue(identity.Email));
            headers.TryAddWithoutValidation("Remote-Groups", ForwardAuthEndpoints.HeaderValue(identity.GroupName));
            headers.TryAddWithoutValidation("Remote-Name", ForwardAuthEndpoints.HeaderValue(identity.NameToShow));
        }

        if (route is not null)
        {
            GateHeaderRules.ApplyRequest(context, route);
        }
    }

    /// <summary>
    /// Whether the gate adds nothing to this <see cref="Data.GateFraming.AppOrHomePort"/> app's answers because it's docked
    /// through the gate (Dock §13.7). Until then, and once the pairing no longer counts, HomePort stays the only one that may
    /// show what the app says nothing about. Looked up once per request.
    /// </summary>
    private static async ValueTask<bool> LeavesFramingAsync(HttpContext http, GateRoute route)
    {
        if (http.Items[LeavesFramingKey] is bool known)
        {
            return known;
        }

        var docked = await Dock.DockGate.PairingAsync(http, route) is { App.GatedChanged: false };
        http.Items[LeavesFramingKey] = docked;
        return docked;
    }

    private static readonly object LeavesFramingKey = new();

    private static async ValueTask TransformResponseAsync(ResponseTransformContext context)
    {
        var response = context.HttpContext.Response;
        if (context.ProxyResponse is null)
        {
            return;
        }

        if (GateMiddleware.Route(context.HttpContext) is { } route)
        {
            HardenResponse(context.HttpContext, route, leaveFraming: route.Framing == Data.GateFraming.AppOrHomePort && await LeavesFramingAsync(context.HttpContext, route));
        }

        if (GateMiddleware.IsPrivate(context.HttpContext))
        {
            if (!response.Headers.CacheControl.ToString().Contains("no-store", StringComparison.OrdinalIgnoreCase))
            {
                response.Headers.CacheControl = "private, no-cache";
            }
        }
        else
        {
            // A guest's answer for an open path keeps the app's caching, but a signed-in browser asking for the same URL
            // gets an answer of its own (identity headers): caches must not hand one to the other. The cookie alone
            // doesn't tell them apart, because the gate ignores the Organizr cookie on cross-site requests.
            AddVary(response.Headers, HeaderNames.Cookie);
            AddVary(response.Headers, "Sec-Fetch-Site");
        }

        // Not on a WebSocket's 101: those headers are the handshake's.
        if (GateMiddleware.Route(context.HttpContext) is { Headers.Count: > 0 } ruled && response.StatusCode != StatusCodes.Status101SwitchingProtocols)
        {
            GateHeaderRules.ApplyResponse(context.HttpContext, ruled);
        }
    }

    /// <summary>
    /// Drops the app's <c>Set-Cookie</c> fields for HomePort's credentials (an app's server could otherwise replace or fix
    /// the portal session on a shared cookie domain), then, except on <c>101</c>, rewrites the framing headers, fixes http
    /// redirects and notes whether a frame was refused. Counts and logs (at most hourly) what it dropped or couldn't read.
    /// </summary>
    private static void HardenResponse(HttpContext http, GateRoute route, bool leaveFraming)
    {
        var services = http.RequestServices;
        var issues = services.GetRequiredService<GateResponseIssues>();
        var logger = services.GetRequiredService<ILogger<GateTransforms>>();
        var headers = http.Response.Headers;
        var antiforgery = services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name;
        foreach (var kind in DropCredentialSetCookies(headers, antiforgery))
        {
            if (issues.Count(route.Id, GateIssue.DroppedCookie))
            {
                LogDroppedCookie(logger, route.Host, kind);
            }
        }

        var appCookies = services.GetRequiredService<GateAppCookies>();
        foreach (var field in headers.SetCookie)
        {
            appCookies.Record(route.Id, SetCookieName(field ?? string.Empty));
        }

        // Before the prefix rewrite, so an app's http:// redirect to the public host gets the prefix like an https one.
        var status = http.Response.StatusCode;
        if (route.FixHttpRedirects && http.Request.IsHttps && status != StatusCodes.Status101SwitchingProtocols)
        {
            GateFramingRewrite.FixHttpRedirect(headers, route.Host, route.PathPrefix is null ? GateHandshake.AppOrigin(http, route.Host) : GatePathPrefix.PublicOrigin(http));
        }

        foreach (var name in GatePathPrefix.Apply(http, route))
        {
            issues.Count(route.Id, GateIssue.HostCookie);
            if (issues.First(route.Id, GateIssue.HostCookie))
            {
                LogHostCookie(logger, route.Host + route.PathPrefix, name.Length > 100 ? name[..100] : name);
            }
        }

        if (status == StatusCodes.Status101SwitchingProtocols)
        {
            return;
        }

        Sso.Jellyfin.JellyfinHandoff.Apply(http, route);
        GateValidators.TagResponse(headers, leaveFraming ? null : route.ValidatorTag);

        // Without a usable HomePort origin there's nothing to allow: the app's own headers stay.
        if (route.PortalOrigin is not { } portal)
        {
            return;
        }

        // A 304, a 206 and a HEAD answer can be merged over a stored GET response: adding a policy there would replace
        // the stored page's whole one.
        var full = status is not (StatusCodes.Status304NotModified or StatusCodes.Status206PartialContent) && !HttpMethods.IsHead(http.Request.Method);
        if (GateFramingRewrite.Apply(headers, leaveFraming ? Data.GateFraming.AppDecides : route.Framing, portal, route.ExtraFrameOrigins, mayAddPolicy: full) == FramingOutcome.Unreadable &&
            issues.Count(route.Id, GateIssue.UnreadablePolicy))
        {
            LogUnreadablePolicy(logger, route.Host);
        }

        var appOrigin = $"{http.Request.Scheme}://{http.Request.Host.ToUriComponent()}";
        if (IsFramedDocument(http) &&
            (route.PathPrefix is null || GateFramingRewrite.SameOrigin(appOrigin, portal)) &&
            GateFramingRewrite.Allows(headers, portal, http.Request.Scheme, appOrigin) is { } allowed)
        {
            services.GetRequiredService<GateFrameHints>().Record(route, refused: !allowed);
        }
    }

    /// <summary>
    /// A page a signed-in, allowed person opened in a frame: <c>Sec-Fetch-Dest</c> is the browser's word, so only callers
    /// the gate named may set or clear the hint everyone sees, and only with a full HTML page (not a redirect, an error,
    /// a 304 that may leave the policy out, or a 204/206).
    /// </summary>
    private static bool IsFramedDocument(HttpContext http)
    {
        var response = http.Response;
        return GateMiddleware.Identity(http) is not null &&
               http.Request.Headers["Sec-Fetch-Dest"].ToString() is "iframe" or "frame" &&
               response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status201Created or StatusCodes.Status202Accepted or StatusCodes.Status203NonAuthoritative &&
               (response.ContentType ?? string.Empty).Split(';')[0].Trim() is var type &&
               (type.Equals("text/html", StringComparison.OrdinalIgnoreCase) || type.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Removes every <c>Set-Cookie</c> field that names one of HomePort's credential cookies (the names
    /// <see cref="KeptCookies"/> never forwards, chunks included, ignoring case, and <c>organizr_token_*</c> always) and
    /// returns the kind of each one dropped (never its value). The name is read as a browser would: a field without a
    /// name (<c>=homeport_session=x</c>, or no <c>=</c> at all) is sent back as its value, so that counts too.
    /// </summary>
    internal static List<string> DropCredentialSetCookies(IHeaderDictionary headers, string? antiforgeryCookie)
    {
        var dropped = new List<string>();
        if (headers.SetCookie.Count == 0)
        {
            return dropped;
        }

        var kept = new List<string?>();
        foreach (var field in headers.SetCookie)
        {
            if (CredentialKind(SetCookieName(field ?? string.Empty), antiforgeryCookie, includeCompat: true) is { } kind)
            {
                dropped.Add(kind);
            }
            else
            {
                kept.Add(field);
            }
        }

        if (dropped.Count > 0)
        {
            headers.SetCookie = new StringValues([.. kept]);
        }

        return dropped;
    }

    /// <summary>A <c>Set-Cookie</c> field's cookie name, read as a browser would (a nameless cookie is named by its value).</summary>
    internal static string SetCookieName(string field)
    {
        var pair = field.Split(';', 2)[0];
        var name = pair.Split('=', 2) is [var before, _] ? before.Trim() : string.Empty;
        if (name.Length > 0)
        {
            return name;
        }

        var value = pair.Contains('=', StringComparison.Ordinal) ? pair[(pair.IndexOf('=', StringComparison.Ordinal) + 1)..] : pair;
        return value.Split('=', 2)[0].Trim();
    }

    private static void AddVary(IHeaderDictionary headers, string name)
    {
        var present = headers.Vary.SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.TrimEntries));
        if (!present.Any(existing => existing == "*" || existing.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            headers.Vary = StringValues.Concat(headers.Vary, name);
        }
    }

    private static readonly HashSet<string> CredentialCookies = new(StringComparer.OrdinalIgnoreCase)
    {
        AuthSetup.CookieName,
        GateHandshake.HostCookie,
        GateHandshake.StateCookie,
        GateHandshake.SecurePrefix + GateHandshake.HostCookie,
        GateHandshake.SecurePrefix + GateHandshake.StateCookie,
        Sso.Jellyfin.JellyfinHandoff.LegacyCookie,
        Sso.Jellyfin.JellyfinHandoff.HandoffCookie,
        Sso.Jellyfin.JellyfinHandoff.BindingCookie,
        Sso.Jellyfin.JellyfinHandshake.StateCookie,
        GateHandshake.SecurePrefix + Sso.Jellyfin.JellyfinHandoff.HandoffCookie,
        GateHandshake.SecurePrefix + Sso.Jellyfin.JellyfinHandoff.BindingCookie,
        GateHandshake.SecurePrefix + Sso.Jellyfin.JellyfinHandshake.StateCookie,
    };

    /// <summary>
    /// The request's cookies without HomePort's own credentials: the session cookie, the Organizr-compatible token
    /// (unless <paramref name="passCompatCookie"/>, for Organizr-era apps that read it), the gate's handshake and host
    /// cookies, Jellyfin's gate hand-off, and the antiforgery cookie (<paramref name="antiforgeryCookie"/>). Without
    /// <paramref name="keepJellyfinCredentials"/> (any host but Jellyfin's) <c>jellyfin_credentials</c> goes too. With
    /// <paramref name="onlyNamed"/> (<see cref="Data.GateCookieForwarding.OnlyNamed"/>) only those names pass (and the
    /// Organizr token when <paramref name="passCompatCookie"/>); otherwise everything else passes, including the
    /// SSO cookies HomePort sets for the apps (<c>connect.sid</c>, <c>jellyfin_credentials</c>, <c>mpt</c>). HomePort's
    /// names, and their <c>C1</c>, <c>C2</c>, ... chunks (<see cref="ChunkBase"/>), are compared ignoring case, as <c>Request.Cookies</c> (which authenticates the caller) reads them, so a
    /// <c>HOMEPORT_SESSION</c> that signs someone in is never handed to the app.
    /// </summary>
    internal static string KeptCookies(
        IEnumerable<string?> cookieHeaders, bool passCompatCookie, string? antiforgeryCookie, IReadOnlyList<string>? onlyNamed = null, bool keepJellyfinCredentials = true)
    {
        var kept = new List<string>();
        foreach (var header in cookieHeaders)
        {
            foreach (var pair in (header ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var name = pair.Split('=', 2)[0].Trim();
                if (CredentialKind(name, antiforgeryCookie, includeCompat: !passCompatCookie) is null &&
                    (keepJellyfinCredentials || !name.Equals(Sso.Jellyfin.JellyfinSso.CredentialsCookie, StringComparison.OrdinalIgnoreCase)) &&
                    (onlyNamed is null || GateCookiePolicy.IsNamed(name, onlyNamed) || (passCompatCookie && name.StartsWith(CompatKeys.CookiePrefix, StringComparison.OrdinalIgnoreCase))))
                {
                    kept.Add(pair);
                }
            }
        }

        return string.Join("; ", kept);
    }

    /// <summary>Which of HomePort's credentials <paramref name="name"/> is (for logs: session, gate, antiforgery, organizr), or null for any other cookie.</summary>
    internal static string? CredentialKind(string name, string? antiforgeryCookie, bool includeCompat)
    {
        var baseName = ChunkBase(name);
        if (baseName.Equals(AuthSetup.CookieName, StringComparison.OrdinalIgnoreCase) || baseName.Equals(SessionCookie.SecureName, StringComparison.OrdinalIgnoreCase))
        {
            return "session";
        }

        if (CredentialCookies.Contains(baseName))
        {
            return "gate";
        }

        if (antiforgeryCookie is not null && baseName.Equals(antiforgeryCookie, StringComparison.OrdinalIgnoreCase))
        {
            return "antiforgery";
        }

        return includeCompat && name.StartsWith(CompatKeys.CookiePrefix, StringComparison.OrdinalIgnoreCase) ? "organizr" : null;
    }

    [LoggerMessage(EventId = 912, Level = LogLevel.Warning, Message = "Gate dropped a Set-Cookie from {Host} for HomePort's {Kind} cookie (logged once an hour per app; see Admin > Gate)")]
    private static partial void LogDroppedCookie(ILogger logger, string host, string kind);

    [LoggerMessage(EventId = 914, Level = LogLevel.Warning, Message = "Gate dropped the __Host- cookie {Name} from {App}: such cookies need Path=/, all of HomePort's address, so they can't work under a path (logged once per app; give the app a subdomain)")]
    private static partial void LogHostCookie(ILogger logger, string app, string name);

    [LoggerMessage(EventId = 913, Level = LogLevel.Warning, Message = "Gate left the framing headers from {Host} unchanged: its Content-Security-Policy couldn't be read (logged once an hour per app)")]
    private static partial void LogUnreadablePolicy(ILogger logger, string host);

    /// <summary>
    /// The cookie a chunk belongs to: ASP.NET's chunking cookie manager splits a large ticket into <c>nameC1</c>,
    /// <c>nameC2</c>, ... (and reads them back ignoring case), so <c>homeport_sessionC2</c> is part of the session.
    /// Any other name is returned as it is.
    /// </summary>
    internal static string ChunkBase(string name)
    {
        var digits = name.Length;
        while (digits > 0 && char.IsAsciiDigit(name[digits - 1]))
        {
            digits--;
        }

        return digits < name.Length && digits > 1 && name[digits - 1] is 'C' or 'c' ? name[..(digits - 1)] : name;
    }
}