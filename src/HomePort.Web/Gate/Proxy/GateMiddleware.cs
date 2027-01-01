using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Net.Http.Headers;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The built-in gate on the request path. <see cref="UseGate"/> runs right after hosting (forwarded headers applied):
/// a request whose host is a gated app never reaches HomePort's own pipeline (cookies, antiforgery, status pages); it
/// goes straight to that app's YARP route, whose pipeline runs <see cref="DecideAsync"/> before forwarding.
/// </summary>
internal static partial class GateMiddleware
{
    /// <summary>Path on a gated host where the host-only cookie handshake lands (<see cref="GateHandshake"/>).</summary>
    public const string HandshakePath = "/.homeport/handshake";

    private const string RouteItem = "homeport:gate-route";
    private const string IdentityItem = "homeport:gate-identity";
    private const string PrivateItem = "homeport:gate-private";
    private const string UserItem = "homeport:gate-user";
    private const string DecidedItem = "homeport:gate-decided";

    // What HomePort's own middleware put on every response; the app's response brings its own.
    private static readonly string[] HomePortResponseHeaders =
        [HeaderNames.ContentSecurityPolicy, HeaderNames.XContentTypeOptions, HeaderNames.XFrameOptions, HeaderNames.StrictTransportSecurity,
         "Referrer-Policy", SecurityHeaders.PermissionsPolicyHeader, SecurityHeaders.OriginAgentClusterHeader, SecurityHeaders.OpenerPolicyHeader,
         SecurityHeaders.ResourcePolicyHeader, SecurityHeaders.TrustedTypesReportOnlyHeader];

    public static void UseGate(this WebApplication app)
    {
        var config = app.Services.GetRequiredService<GateConfig>();
        var options = app.Services.GetRequiredService<HomePortOptions>();
        var hosts = app.Services.GetRequiredService<UnknownHosts>();
        var accessLog = app.Services.GetRequiredService<GateAccessLog>();
        var connections = app.Services.GetRequiredService<GateConnections>();
        app.Use(async (context, next) =>
        {
            await config.CheckExternalAsync(context.RequestServices, context.RequestAborted);
            // Before the app and the person are looked up: a change from here on is looked at again (GateConnections).
            var decided = connections.Now;
            // An app with a host of its own, or a path-mode app under its prefix on one of HomePort's own names: such a
            // request never reaches HomePort's own pages, so none of them is ever served under an app's prefix. Any other
            // name gets nothing of HomePort's (UnknownHosts).
            var route = config.Match(context.Request.Host);
            if (route is null)
            {
                if (await hosts.RefuseAsync(context))
                {
                    return;
                }

                // At the server's own address there are no apps (EdgeRequests.IsLocal).
                route = Https.EdgeRequests.IsLocal(context) ? null : config.MatchPath(context.Request.Path);
            }

            if (route is null)
            {
                await next(context);
                return;
            }

            context.Items[DecidedItem] = decided;
            var measure = accessLog.Start(context);
            var failed = true;
            try
            {
                await HandleAsync(context, route, config, options);
                failed = false;
            }
            finally
            {
                if (measure is not null)
                {
                    accessLog.Finish(context, route, measure, TrustedProxy.Networks(context, options), failed);
                }
            }
        });
    }

    private static async Task HandleAsync(HttpContext context, GateRoute route, GateConfig config, HomePortOptions options)
    {
        if (context.Features.Get<IStatusCodePagesFeature>() is { } statusPages)
        {
            statusPages.Enabled = false;
        }

        foreach (var header in HomePortResponseHeaders)
        {
            context.Response.Headers.Remove(header);
        }

        // The exception handler runs the rest of the pipeline again for its error page; don't proxy that.
        if (context.Features.Get<IExceptionHandlerFeature>() is not null)
        {
            await GatePages.ErrorAsync(context);
            return;
        }

        SetRoute(context, route);

        if (route.PathPrefix is null && context.Request.Path.StartsWithSegments(Dock.DockGateProof.PathPrefix.TrimEnd('/'), out var dockNonce) &&
            dockNonce.Value is ['/', .. var dockRest] && !dockRest.Contains('/'))
        {
            await Dock.DockGateProof.AnswerAsync(context, route, dockRest);
            return;
        }

        if (GateDockCors.IsPreflight(context.Request) && await GateDockCors.PreflightAsync(context, route))
        {
            return;
        }

        // A LAN-only app or path has nothing for anyone else, the gate's own paths (handshake, bar script) included.
        var appPath = route.AppPath(context.Request.Path);
        var lanOnly = GatePathRules.Access(route, appPath).LanOnly;
        if (lanOnly && !GateRules.IsLan(route, context, TrustedProxy.Networks(context, options)))
        {
            await RefuseOffLanAsync(context, route);
            return;
        }

        if (GatePaths.Refuses(route, context.Request.Path.Value))
        {
            if (GateRules.IsBrowserNavigation(context.Request))
            {
                await GatePages.BadPathAsync(context);
            }
            else
            {
                GatePages.Status(context, StatusCodes.Status400BadRequest);
                await GateDockCors.RefusalAsync(context, route);
            }

            return;
        }

        // A page at the bare prefix (/jellyfin) would resolve the app's relative links against / and leave its path, so
        // the browser goes to /jellyfin/ first, as a web server does for a folder. The query goes along.
        if (route.PathPrefix is { } prefix && context.Request.Path.Value?.Length == prefix.Length &&
            (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = context.Request.PathBase + context.Request.Path + "/" + context.Request.QueryString;
            context.Response.Headers.CacheControl = "no-store";
            return;
        }

        // HomePort asking whether an app's address still reaches it (WildcardProbe): nothing but the random answer to a
        // probe HomePort itself started, so it needs no sign-in.
        if (route.PathPrefix is null && context.Request.Path.StartsWithSegments(WildcardProbe.PathPrefix.TrimEnd('/'), out var nonce) &&
            nonce.Value is ['/', .. var rest] && !rest.Contains('/'))
        {
            await WildcardProbes.AnswerAsync(context, rest);
            return;
        }

        if (route.PathPrefix is null && context.Request.Path.Equals(HandshakePath, StringComparison.OrdinalIgnoreCase))
        {
            await GateHandshake.RedeemAsync(context, route);
            return;
        }

        if (route.PathPrefix is null && context.Request.Path.Equals(Sso.Jellyfin.JellyfinHandshake.CallbackPath, StringComparison.OrdinalIgnoreCase))
        {
            await Sso.Jellyfin.JellyfinHandshake.RedeemAsync(context, route);
            return;
        }

        if (BarScript.IsRequest(appPath))
        {
            await BarScript.ServeAsync(context, route, lanOnly);
            return;
        }

        if (BarProfile.IsRequest(appPath))
        {
            await BarProfile.ServeAsync(context, route);
            return;
        }

        if (config.EndpointFor(route) is not { RequestDelegate: { } proxy } endpoint)
        {
            await GatePages.UnavailableAsync(context);
            return;
        }

        context.SetEndpoint(endpoint);
        await proxy(context);
    }
    internal static void SetRoute(HttpContext http, GateRoute route) => http.Items[RouteItem] = route;

    /// <summary>The gated app this request is for (set by <see cref="UseGate"/>), or null.</summary>
    public static GateRoute? Route(HttpContext http) => http.Items.TryGetValue(RouteItem, out var value) ? value as GateRoute : null;

    /// <summary>The signed-in, allowed user to name to the app, or null (a guest let in by the app's mode).</summary>
    public static ForwardAuthIdentity? Identity(HttpContext http) => http.Items.TryGetValue(IdentityItem, out var value) ? value as ForwardAuthIdentity : null;

    /// <summary>The response is gated content, so browsers must check access again before reusing it.</summary>
    public static bool IsPrivate(HttpContext http) => http.Items.ContainsKey(PrivateItem);

    /// <summary>The user name of the signed-in caller the gate saw (allowed or not), or null for a guest; for the access log only.</summary>
    public static string? UserName(HttpContext http) => http.Items.TryGetValue(UserItem, out var value) ? value as string : null;

    /// <summary>
    /// The first step of every gate route's YARP pipeline: maintenance, then the access decision for the app's mode, then
    /// forwarding, then a friendly page if the app couldn't be reached.
    /// </summary>
    public static async Task DecideAsync(HttpContext http, RequestDelegate next)
    {
        // Only requests UseGate matched to this very route are proxied (routing alone saw the host before forwarded headers).
        if (Route(http) is not { } route)
        {
            await GatePages.NotFoundAsync(http);
            return;
        }

        // The endpoint YARP runs must be the one built from the policy snapshot UseGate matched (same app, same reload).
        // A reload in between gives a different id: fail closed with the "try again" page instead of mixing the two.
        if (http.GetRouteModel().Config.RouteId != route.RouteId)
        {
            await GatePages.UnavailableAsync(http);
            return;
        }

        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GateMiddleware).FullName!);
        var trusted = TrustedProxy.Networks(http, services.GetRequiredService<HomePortOptions>());
        var access = GatePathRules.Access(route, route.AppPath(http.Request.Path));
        var lan = (access.LanOnly || access.Need == GateNeed.SignInUnlessLan) && GateRules.IsLan(route, http, trusted);
        if (GateDockCors.IsPreflight(http.Request) && await Dock.DockGate.PairingAsync(http, route) is not null)
        {
            if (access.Refuses(lan))
            {
                await RefuseOffLanAsync(http, route);
                return;
            }
            if (route.Maintenance)
            {
                await GatePages.MaintenanceAsync(http, route);
                return;
            }
        }
        await Sso.Jellyfin.JellyfinHandoff.CheckAsync(http, route);

        // LAN-only comes first: someone off the LAN learns nothing, not even that the app is in maintenance.
        if (access.Refuses(lan))
        {
            await RefuseOffLanAsync(http, route);
            return;
        }

        if (route.Maintenance)
        {
            await GatePages.MaintenanceAsync(http, route);
            return;
        }

        // The compat cookie is SameSite=None: on a request another site's page made, only the HomePort cookie counts.
        var caller = await CallerAsync(http, route, http.RequestAborted);
        var allowed = GateRules.IsAllowed(route, caller, access);
        var needsSignIn = access.NeedsSignIn(lan);
        if (caller.UserId is not null)
        {
            http.Items[UserItem] = caller.Username;
        }

        if (needsSignIn && !allowed)
        {
            LogDenied(logger, route.Host, caller.Username);
            services.GetRequiredService<GateDenials>().Count(route.Id);
            await DenyAsync(http, route, caller);
            return;
        }

        if (GateDockCors.IsPreflight(http.Request) && await Dock.DockGate.PairingAsync(http, route) is not null)
        {
            GatePages.Status(http, StatusCodes.Status405MethodNotAllowed);
            return;
        }

        LogAllowed(logger, route.Host, caller.Username, needsSignIn);
        // Open mode only routes: the app is told who someone is only on a path a rule put behind sign-in.
        if (allowed && (route.Mode != Data.GateMode.Open || needsSignIn))
        {
            http.Items[IdentityItem] = caller;
        }

        // Only an anonymous request for a path open to everyone may keep the app's public caching: anything gated (LAN
        // guests included), anything carrying identity headers and anything a signed-in browser asked for is private, so
        // no shared cache serves it to others.
        // So is the guest answer to a rejected Organizr cookie (stale, or from another address under matchUserIP): the
        // same cookie may be good elsewhere or later, and a cache must not replay that answer then.
        // So is one carrying a Jellyfin hand-off's binding, which the gate checks on every request (JellyfinHandoff).
        if (!access.IsPublic || needsSignIn || caller.UserId is not null || caller.StaleCookie || Sso.Jellyfin.JellyfinHandoff.MustRevalidate(http))
        {
            http.Items[PrivateItem] = true;
        }

        // An upload over the app's limit gets a plain 413: at once when its length says so, else when Kestrel stops it.
        if (route.MaxRequestBodyBytes is { } limit && http.Request.ContentLength > limit)
        {
            GatePages.Status(http, StatusCodes.Status413PayloadTooLarge);
            return;
        }

        // A browser opening Jellyfin's web page without its credentials: hand over the HomePort sign-in's, if there is one.
        if (Sso.Jellyfin.JellyfinHandshake.ShouldStart(http, route))
        {
            Sso.Jellyfin.JellyfinHandshake.Start(http, route);
            Sso.Jellyfin.JellyfinHandoff.Apply(http, route);
            return;
        }

        // Followed while it's open, so it ends when the person's access does.
        var connections = services.GetRequiredService<GateConnections>();
        using (connections.Open(http, route, caller, IsTold(http, route, caller), http.Items[DecidedItem] as GateMoment ?? connections.Now))
        {
            await next(http);
        }

        if (http.GetForwarderErrorFeature() is { Exception: { } error } && IsTooLarge(error) && !http.Response.HasStarted)
        {
            GatePages.Status(http, StatusCodes.Status413PayloadTooLarge);
            return;
        }

        if (http.GetForwarderErrorFeature() is not null && !http.Response.HasStarted &&
            http.Response.StatusCode is StatusCodes.Status502BadGateway or StatusCodes.Status503ServiceUnavailable or StatusCodes.Status504GatewayTimeout)
        {
            await GatePages.UnavailableAsync(http);
        }
    }

    /// <summary>
    /// Whether the app is told who <paramref name="caller"/> is: in the <c>Remote-*</c> headers, or by the
    /// Organizr-compatible token an app may be set to get. Open mode only routes. Header rules can't name anyone, and an
    /// app's own sign-in (one HomePort's single sign-on got included) is the app's to end.
    /// </summary>
    private static bool IsTold(HttpContext http, GateRoute route, ForwardAuthIdentity caller) =>
        (route.SendIdentityHeaders && Identity(http) is not null) ||
        (route.PassPortalCookies && (route.Mode != Data.GateMode.Open || Identity(http) is not null) && caller.UserId is not null &&
         http.Request.Cookies.Keys.Any(name => name.StartsWith(CompatKeys.CookiePrefix, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The gate's HomePort identity, including the host-only handshake when the app uses it.</summary>
    internal static Task<ForwardAuthIdentity> CallerAsync(HttpContext http, GateRoute route, CancellationToken cancellationToken) =>
        route.HostOnlyCookie
            ? GateHandshake.ReadHostCookieAsync(http, route, cancellationToken)
            : ForwardAuthCaller.ResolveAsync(http, allowApiKey: false, allowCompatCookie: !GateRules.IsCrossSite(http.Request, http.Request.HostName(),
                http.RequestServices.GetRequiredService<GateConfig>().SharedCookieDomain), cancellationToken);

    // YARP notes Kestrel's "request body too large" as a client error, alone or with the failed copy to the app (inner exceptions included).
    private static bool IsTooLarge(Exception? e) => e switch
    {
        null => false,
        Microsoft.AspNetCore.Http.BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } => true,
        AggregateException all => all.InnerExceptions.Any(IsTooLarge),
        _ => IsTooLarge(e.InnerException),
    };

    private static async Task DenyAsync(HttpContext http, GateRoute route, ForwardAuthIdentity caller)
    {
        ClearJellyfinHandoffOnStart(http, route);
        var portal = SignInLinks.PortalBase(http);
        var browser = GateRules.IsBrowserNavigation(http.Request);
        if (caller.UserId is not null)
        {
            if (browser)
            {
                await GatePages.ForbiddenAsync(http, portal + "/");
            }
            else
            {
                GatePages.Status(http, StatusCodes.Status403Forbidden);
                await GateDockCors.RefusalAsync(http, route);
            }

            return;
        }

        if (http.Request.Headers["Sec-Fetch-Dest"] == "iframe" && await Dock.DockGate.PairingAsync(http, route) is { } pairing &&
            !pairing.App.GatedPaused && !pairing.App.GatedChanged)
        {
            GatePages.Status(http, StatusCodes.Status302Found);
            http.Response.Headers.Location = GateDockSignin.StartUrl(http, route, ReturnUrl(http));
            return;
        }

        if (!browser)
        {
            GatePages.Status(http, StatusCodes.Status401Unauthorized);
            await GateDockCors.RefusalAsync(http, route);
            return;
        }

        var returnUrl = ReturnUrl(http);
        GatePages.Status(http, StatusCodes.Status302Found);
        http.Response.Headers.Location = route.HostOnlyCookie
            ? GateHandshake.StartUrl(http, route, returnUrl)
            : SignInLinks.SignInUrl(http, returnUrl);
    }

    /// <summary>
    /// A client off the LAN asking for a LAN-only app or path: a plain 403 (a page for browsers), never a sign-in
    /// redirect, since signing in wouldn't help.
    /// </summary>
    internal static async Task RefuseOffLanAsync(HttpContext http, GateRoute route)
    {
        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GateMiddleware).FullName!);
        LogOffLan(logger, route.Host);
        services.GetRequiredService<GateDenials>().Count(route.Id);
        ClearJellyfinHandoffOnStart(http, route);
        if (GateRules.IsBrowserNavigation(http.Request))
        {
            await GatePages.LanOnlyAsync(http);
        }
        else
        {
            GatePages.Status(http, StatusCodes.Status403Forbidden);
            await GateDockCors.RefusalAsync(http, route);
        }
    }

    // A refused caller gets no app answer, so the stale Jellyfin cookies CheckAsync found go with the gate's answer.
    // Registered for when the headers go out: the gate's answers clear the response first.
    private static void ClearJellyfinHandoffOnStart(HttpContext http, GateRoute route) =>
        http.Response.OnStarting(() =>
        {
            Sso.Jellyfin.JellyfinHandoff.Apply(http, route);
            return Task.CompletedTask;
        });

    /// <summary>The URL the browser asked for, on the gated host (null when it is absurdly long).</summary>
    internal static string? ReturnUrl(HttpContext http)
    {
        var request = http.Request;
        var url = UriHelper.BuildAbsolute(request.Scheme, request.Host, request.PathBase, request.Path, request.QueryString);
        return url.Length <= 4000 ? url : UriHelper.BuildAbsolute(request.Scheme, request.Host, request.PathBase, request.Path) is { Length: <= 4000 } path ? path : null;
    }

    [LoggerMessage(EventId = 910, Level = LogLevel.Debug, Message = "Gate denied {Host} to {User}")]
    private static partial void LogDenied(ILogger logger, string host, string user);

    [LoggerMessage(EventId = 911, Level = LogLevel.Debug, Message = "Gate allowed {Host} to {User} (sign-in needed: {NeedsSignIn})")]
    private static partial void LogAllowed(ILogger logger, string host, string user, bool needsSignIn);

    [LoggerMessage(EventId = 912, Level = LogLevel.Debug, Message = "Gate refused {Host} to a client off the LAN")]
    private static partial void LogOffLan(ILogger logger, string host);
}

/// <summary>Denied gate requests per app in the current hour, for the admin page (one counter per configured app).</summary>
internal sealed class GateDenials(TimeProvider time)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Counter> _counters = new();

    public void Count(int appId)
    {
        var hour = time.GetUtcNow().ToUnixTimeSeconds() / 3600;
        _counters.AddOrUpdate(appId, _ => new Counter(hour, 1), (_, current) => current.Hour == hour ? current with { Count = current.Count + 1 } : new Counter(hour, 1));
    }

    public int ThisHour(int appId) =>
        _counters.TryGetValue(appId, out var counter) && counter.Hour == time.GetUtcNow().ToUnixTimeSeconds() / 3600 ? counter.Count : 0;

    private sealed record Counter(long Hour, int Count);
}
