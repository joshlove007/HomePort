using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using HomePort.Data;
using HomePort.Web.Compat;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate;

/// <summary>
/// Forward auth for reverse proxies. The Organizr-compatible <c>/api/v2/auth/{group}</c> family (docs/spec/api/auth.md,
/// compatibility.md §A) answers 200 or 401 for the nginx gate; the native <c>/auth/check</c> answers 200, 401 (not signed
/// in, with an <c>X-HomePort-Signin</c> link) or 403 (signed in, not allowed), by a group or, with <c>?app=</c>, by one
/// built-in gate app's rules. Both accept any HTTP method, need no body
/// and run before authentication (see <see cref="ForwardAuthSetup.UseForwardAuth"/>), so they never set a cookie.
/// See docs/forward-auth.md.
/// </summary>
internal static class ForwardAuthEndpoints
{
    public const string SignInHeader = "X-HomePort-Signin";

    private static readonly string[] CompatPrefixes = ["/api/v2/auth", "/api/v2/organizr-auth"];

    /// <summary>The Organizr-compatible forward-auth routes. They answer any method, so the OpenAPI generator skips them.</summary>
    public static readonly string[] CompatPatterns =
    [
        .. CompatPrefixes.SelectMany(prefix => new[] { prefix, prefix + "/{group}", prefix + "/{group}/{type}", prefix + "/{group}/{type}/{ips}" }),
        "/api/v2/auth-",
        "/api/v2/auth-{group}",
    ];

    public static void MapForwardAuthEndpoints(this IEndpointRouteBuilder app)
    {
        foreach (var prefix in CompatPrefixes)
        {
            Map(app, prefix, (HttpContext http, CancellationToken ct) => CompatCheckAsync(http, null, null, null, ct));
            Map(app, prefix + "/{group}", (string group, HttpContext http, CancellationToken ct) => CompatCheckAsync(http, group, null, null, ct));
            Map(app, prefix + "/{group}/{type}", (string group, string type, HttpContext http, CancellationToken ct) => CompatCheckAsync(http, group, type, null, ct));
            Map(app, prefix + "/{group}/{type}/{ips}", (string group, string type, string ips, HttpContext http, CancellationToken ct) => CompatCheckAsync(http, group, type, ips, ct));
        }

        Map(app, "/api/v2/auth-", (HttpContext http, CancellationToken ct) => CompatCheckAsync(http, null, null, null, ct));
        Map(app, "/api/v2/auth-{group}", (string group, HttpContext http, CancellationToken ct) => CompatCheckAsync(http, group, null, null, ct));

        // Organizr's v1 form, GET /api/?v1/auth&group=N, only redirects to the v2 route.
        app.MapGet("/api", (HttpContext http) => http.Request.Query.ContainsKey("v1/auth")
            ? Results.Redirect($"{http.Request.PathBase}/api/v2/auth?group={Uri.EscapeDataString(http.Request.Query["group"].ToString())}")
            : Results.NotFound()).WithMetadata(ForwardAuthSetup.Marker);

        Map(app, "/auth/check", NativeCheckAsync);
    }

    private static void Map(IEndpointRouteBuilder app, string pattern, Delegate handler) =>
        app.Map(pattern, handler).WithMetadata(ForwardAuthSetup.Marker);

    private static async Task<IResult> CompatCheckAsync(HttpContext http, string? group, string? type, string? ips, CancellationToken cancellationToken)
    {
        // `?group=N` wins: Organizr rewrites any request carrying it to auth-<N>.
        if (http.Request.Query["group"] is { Count: > 0 } query)
        {
            group = query[0];
        }

        bool? allowList = false;
        if (type is not null && (allowList = ClientLists.IsAllowList(type)) is null)
        {
            return OrganizrResponse.Error($"{type} is not a valid type", StatusCodes.Status401Unauthorized);
        }

        var listed = type is null ? ClientLists.InertList : ips ?? ClientLists.InertList;
        var allow = ClientLists.Combine(allowList == true ? listed : null, http.Request.Query["whitelist"].ToString());
        var deny = ClientLists.Combine(allowList == false ? listed : null, http.Request.Query["blacklist"].ToString());

        var threshold = await ThresholdAsync(http, group, GroupLevels.Admin, cancellationToken);
        var caller = await ForwardAuthCaller.ResolveAsync(http, allowApiKey: true, cancellationToken);
        var clientIp = ClientLists.ClientIp(http);
        // A stale Organizr cookie makes the caller a guest; Organizr then reports this address, in the body and the header.
        var email = caller.StaleCookie ? User.GuestEmail : caller.Email;
        var data = new Dictionary<string, object?>
        {
            ["user"] = caller.Username,
            ["group"] = caller.GroupId,
            ["email"] = email,
            ["user_ip"] = clientIp,
            ["requested_group"] = threshold,
            ["uuid"] = http.Request.Cookies["organizr_user_uuid"] is { Length: > 0 } uuid ? uuid : "n/a",
        };

        var resolvable = await ResolvableNamesAsync(http, allow, deny, cancellationToken);
        var lookups = http.RequestServices.GetRequiredService<HostNameLookups>();
        if (await ClientLists.ContainsAsync(allow, clientIp, resolvable, lookups, unknownIsListed: false, cancellationToken))
        {
            return OrganizrResponse.Success(data, "User is whitelisted");
        }

        if (await ClientLists.ContainsAsync(deny, clientIp, resolvable, lookups, unknownIsListed: true, cancellationToken))
        {
            return OrganizrResponse.Error("User is blacklisted", StatusCodes.Status401Unauthorized, data);
        }

        // Blocked or disabled accounts have no valid session, so they are guests here.
        if (GroupLevels.Allows(caller.GroupId, threshold))
        {
            var headers = http.Response.Headers;
            headers["X-Organizr-User"] = HeaderValue(caller.Username);
            headers["X-Organizr-Email"] = HeaderValue(email);
            headers["X-Organizr-Group"] = caller.GroupId.ToString(CultureInfo.InvariantCulture);
            AddRemoteHeaders(http, caller);
            return OrganizrResponse.Success(data, "User is authorized");
        }

        var redirect = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<ForwardAuthRedirectSettings>(ForwardAuthRedirectSettings.Section, cancellationToken);
        // The header only counts from a trusted proxy; anyone else could ask for a redirect answer.
        if (redirect.ForwardAuthRedirect || (Hosting.TrustedProxy.IsDirectPeer(http) && http.Request.Headers["X-Forwarded-Server"].ToString() == "traefik"))
        {
            // Organizr's "Traefik mode": an empty 401 whose Location points at the portal, with the page asked for. A
            // configured portal URL gets Organizr's ?return= (inserted before any #fragment); HomePort's own address gets
            // its sign-in page with ?rd=, which is what HomePort reads (the same validated return URL either way).
            var returnUrl = await SignInLinks.ReturnUrlAsync(http, null, cancellationToken);
            http.Response.Headers.Location =
                Uri.TryCreate(redirect.ForwardAuthRedirectUrl?.Trim(), UriKind.Absolute, out var configured) && configured.Scheme is "http" or "https"
                    ? returnUrl is null ? configured.AbsoluteUri : QueryHelpers.AddQueryString(configured.AbsoluteUri, "return", returnUrl)
                    : SignInLinks.SignInUrl(http, returnUrl);
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        return OrganizrResponse.Error("User is not Authorized or User is locked", StatusCodes.Status401Unauthorized, data);
    }

    /// <summary>
    /// The host names list entries may look up (<see cref="GateSettings.ResolvableHostNames"/>). Settings are only read
    /// when a list has a host name at all.
    /// </summary>
    private static async Task<IReadOnlySet<string>> ResolvableNamesAsync(HttpContext http, List<string> allow, List<string> deny, CancellationToken cancellationToken)
    {
        if (!allow.Concat(deny).Any(ClientLists.IsHostName))
        {
            return FrozenSet<string>.Empty;
        }

        var gate = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        return gate.ResolvableHostNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<IResult> NativeCheckAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var query = http.Request.Query;
        if (RequestedApp(http) is { } app)
        {
            return await AppCheckAsync(http, app, cancellationToken);
        }

        // An app named outright that can't be used here (unknown, turned off, or the caller isn't a trusted proxy) is
        // refused: the group check could let in more than the app's own rules would. Only app=auto falls back to it.
        if (query["app"] is { Count: > 0 } named && !(named.Count == 1 && named[0] == "auto"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (LeavesFolder(http, route: null))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var threshold = await ThresholdAsync(http, query["group"].FirstOrDefault(), GroupLevels.AnySignedIn, cancellationToken);
        // As with app=: the Organizr cookie doesn't count on another site's request. Without the app's name (no proxy said
        // it), the app is on the cookie's own domain or, when only HomePort's host has the cookie, there on another port.
        var appHost = Hosting.TrustedProxy.ForwardedHost(http) is { } forwarded ? new HostString(forwarded).HostName()
            : Uri.TryCreate(SignInLinks.PortalBase(http), UriKind.Absolute, out var portal) ? portal.HostName() : string.Empty;
        var crossSite = GateRules.IsCrossSite(http.Request, appHost, http.RequestServices.GetRequiredService<GateConfig>().SharedCookieDomain);
        var caller = await ForwardAuthCaller.ResolveAsync(http, allowApiKey: false, allowCompatCookie: !crossSite, cancellationToken);
        if (GroupLevels.Allows(caller.GroupId, threshold))
        {
            AddRemoteHeaders(http, caller);
            return Results.StatusCode(StatusCodes.Status200OK);
        }

        if (caller.UserId is not null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await SignInAnswerAsync(http, cancellationToken);
    }

    /// <summary>
    /// The gate app whose rules <c>?app=</c> asks for, or null: <c>app=auto</c> is the app named by
    /// <c>X-Forwarded-Host</c>, any other value names the app's host itself. Only a trusted proxy can ask (its forwarded
    /// client address and page are what the rules go by), and only for an enabled app.
    /// </summary>
    private static GateRoute? RequestedApp(HttpContext http)
    {
        var app = http.Request.Query["app"];
        if (app.Count != 1 || string.IsNullOrEmpty(app[0]) || !Hosting.TrustedProxy.IsDirectPeer(http))
        {
            return null;
        }

        var host = app[0] == "auto" ? Hosting.TrustedProxy.ForwardedHost(http) : app[0];
        return http.RequestServices.GetRequiredService<GateConfig>().MatchForwardAuth(host);
    }

    /// <summary>
    /// The check by one gate app's rules (docs/forward-auth.md "One app's rules"), as the built-in gate decides them: its
    /// mode, group, allow lists, LAN networks and path rules. The client address is the trusted proxy's
    /// <c>X-Forwarded-For</c> entry, the page its <c>X-Forwarded-Uri</c> or <c>X-Original-URI</c>; without a usable page
    /// every path rule applies at once. Off the LAN for a LAN-only app or path is a 403, never a sign-in.
    /// </summary>
    private static async Task<IResult> AppCheckAsync(HttpContext http, GateRoute route, CancellationToken cancellationToken)
    {
        var trusted = Hosting.TrustedProxy.Networks(http, http.RequestServices.GetRequiredService<Hosting.HomePortOptions>());
        var forwarded = ForwardedPath(http);
        var log = http.RequestServices.GetRequiredService<GateAccessLog>();
        string? signedIn = null;
        if (log.Enabled)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            http.Response.OnCompleted(() =>
            {
                log.Check(http, route, forwarded?.Value, signedIn, trusted, started);
                return Task.CompletedTask;
            });
        }

        var access = forwarded is { } path ? GatePathRules.Access(route, path) : GatePathRules.UnknownPathAccess(route);
        var lan = (access.LanOnly || access.Need == GateNeed.SignInUnlessLan) && GateRules.IsLan(route, http, trusted);
        if (access.Refuses(lan) || LeavesFolder(http, route))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        // Opt-in, for proxies that pass the check's answer to the browser (Traefik, Caddy): nginx would take a 503 as its
        // own error. After the LAN refusal, as in the gate.
        if (route.Maintenance && http.Request.Query["maintenance"].ToString() == "1")
        {
            await GatePages.MaintenanceAsync(http, route);
            return Results.Empty;
        }

        // As in the gate: the Organizr cookie is SameSite=None, so on a request another site's page made only HomePort's own counts.
        var crossSite = GateRules.IsCrossSite(http.Request, route.Host, http.RequestServices.GetRequiredService<GateConfig>().SharedCookieDomain);
        var caller = await ForwardAuthCaller.ResolveAsync(http, allowApiKey: false, allowCompatCookie: !crossSite, cancellationToken);
        signedIn = caller.UserId is null ? null : caller.Username;
        var allowed = GateRules.IsAllowed(route, caller, access);
        var needsSignIn = access.NeedsSignIn(lan);
        if (needsSignIn && !allowed)
        {
            return caller.UserId is not null
                ? Results.StatusCode(StatusCodes.Status403Forbidden)
                : await SignInAnswerAsync(http, cancellationToken);
        }

        // Open mode only routes: the app is told who someone is only on a path a rule put behind sign-in.
        if (allowed && route.SendIdentityHeaders && (route.Mode != GateMode.Open || needsSignIn))
        {
            AddRemoteHeaders(http, caller);
        }

        return Results.StatusCode(StatusCodes.Status200OK);
    }

    /// <summary>
    /// Whether the page, in whichever header it came, may lead out of the app's folder on its server, where the gate's rule
    /// (<see cref="GatePaths"/>) holds: for a <paramref name="route"/> that is a folder, and for any app whose proxy says
    /// <c>folder=1</c>. So does a page that can't be relied on (<see cref="PagePath"/>), or none from such a proxy.
    /// </summary>
    private static bool LeavesFolder(HttpContext http, GateRoute? route)
    {
        var told = http.Request.Query["folder"].ToString() == "1";
        if (!told && (route is null || !GatePaths.HasFolder(route)))
        {
            return false;
        }

        List<string?> pages = [.. http.Request.Headers["X-Forwarded-Uri"], .. http.Request.Headers["X-Original-URI"]];
        return (told && pages.Count == 0) || pages.Any(page => PagePath(page) is null || GatePaths.MayClimb(page!.Split('?')[0]));
    }

    /// <summary>
    /// The decoded path of the page the browser asked for, from a trusted proxy's <c>X-Forwarded-Uri</c> or
    /// <c>X-Original-URI</c>, or null when it isn't known: no such header, more than one value, the two disagreeing (a
    /// proxy that sets one may pass on whatever the browser sent as the other), not a path, one with a <c>#</c>, or one with <c>.</c> or
    /// <c>..</c> segments. Percent-escapes are decoded as Kestrel decodes them for the gate, except that an encoded slash
    /// stays encoded, so the rules see the path as ambiguous, as the gate does.
    /// </summary>
    internal static PathString? ForwardedPath(HttpContext http)
    {
        if (!Hosting.TrustedProxy.IsDirectPeer(http))
        {
            return null;
        }

        var headers = http.Request.Headers;
        var forwarded = headers["X-Forwarded-Uri"];
        var original = headers["X-Original-URI"];
        if (forwarded.Count > 1 || original.Count > 1 ||
            (forwarded.Count == 1 && original.Count == 1 && forwarded[0] != original[0]))
        {
            return null;
        }

        var uri = forwarded.Count == 1 ? forwarded[0] : original.Count == 1 ? original[0] : null;
        return PagePath(uri);
    }

    /// <summary>The path of a request target as <see cref="ForwardedPath"/> reads it, or null when it can't be relied on.</summary>
    internal static PathString? PagePath(string? uri)
    {
        // A request target never carries a fragment, so a '#' is part of the path for whoever reads it next: not known.
        if (uri is null || !uri.StartsWith('/') || uri.Length > 8000 || uri.Contains('#'))
        {
            return null;
        }

        var end = uri.IndexOf('?');
        var raw = end < 0 ? uri : uri[..end];
        var path = Uri.UnescapeDataString(raw.Replace("%2F", "%252F", StringComparison.OrdinalIgnoreCase));
        // A path with a control character can be read in more than one way, so here it means "not known" too. The
        // proxy hands the app the path as the browser sent it, so dot segments aren't resolved for it either: /admin/../api
        // may well be under /admin for the app.
        if (path.Any(char.IsControl) || path.Split('/').Any(segment => segment is "." or ".."))
        {
            return null;
        }

        return new PathString(path);
    }

    /// <summary>
    /// The answer for someone not signed in: a 401 with the sign-in link in <see cref="SignInHeader"/> (nginx), or with
    /// <c>redirect=1</c> a 302 to it, for proxies that pass the check's answer to the browser (Traefik, Caddy).
    /// </summary>
    private static async Task<IResult> SignInAnswerAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var query = http.Request.Query;
        var signIn = SignInLinks.SignInUrl(http, await SignInLinks.ReturnUrlAsync(http, query["rd"].FirstOrDefault(), cancellationToken));
        if (query["redirect"].ToString() is "1" or "true")
        {
            return Results.Redirect(signIn);
        }

        http.Response.Headers[SignInHeader] = signIn;
        return Results.StatusCode(StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// The group threshold: a number, or else a tab name (the group of the first tab whose name contains it, ignoring
    /// case, 0 when none does), or <paramref name="fallback"/> when there is none.
    /// </summary>
    internal static async Task<int> ThresholdAsync(HttpContext http, string? group, int fallback, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(group))
        {
            return fallback;
        }

        if (int.TryParse(group, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var level))
        {
            return level;
        }

        if (group.Length > 100)
        {
            return GroupLevels.Admin;
        }

        var pattern = "%" + group.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%";
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        return await db.Tabs.AsNoTracking()
            .Where(t => EF.Functions.Like(t.Name, pattern, @"\"))
            .OrderBy(t => t.Id)
            .Select(t => (int?)t.GroupId)
            .FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.Admin;
    }

    // The usual reverse-proxy identity headers (Authelia, Authentik, Caddy, Traefik setups), for signed-in people only.
    private static void AddRemoteHeaders(HttpContext http, ForwardAuthIdentity caller)
    {
        if (caller.UserId is null)
        {
            return;
        }

        var headers = http.Response.Headers;
        headers["Remote-User"] = HeaderValue(caller.Username);
        headers["Remote-Email"] = HeaderValue(caller.Email);
        headers["Remote-Groups"] = HeaderValue(caller.GroupName);
        headers["Remote-Name"] = HeaderValue(caller.NameToShow);
    }

    /// <summary>
    /// A value safe for a response header that never maps two names to the same header: visible ASCII and inner spaces
    /// are kept as they are (<c>Organizr API</c>, <c>Power User</c>), and every other byte of the UTF-8 text (control
    /// characters, anything non-ASCII, a leading or trailing space, which HTTP would trim) and <c>%</c> itself are
    /// percent-encoded. So <c>josé</c> (<c>jos%C3%A9</c>) and <c>jos%C3%A9</c> (<c>jos%25C3%25A9</c>) stay apart.
    /// </summary>
    internal static string HeaderValue(string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        var text = new StringBuilder();
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            var keep = (b is > (byte)' ' and < 0x7F && b != (byte)'%') || (b == (byte)' ' && i > 0 && i < bytes.Length - 1);
            if (keep)
            {
                text.Append((char)b);
            }
            else
            {
                text.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return text.ToString();
    }
}
