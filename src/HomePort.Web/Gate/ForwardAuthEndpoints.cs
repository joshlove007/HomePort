using System.Collections.Frozen;
using System.Globalization;
using HomePort.Data;
using HomePort.Web.Compat;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate;

/// <summary>
/// Forward auth for reverse proxies. The Organizr-compatible <c>/api/v2/auth/{group}</c> family (docs/spec/api/auth.md,
/// compatibility.md §A) answers 200 or 401 for the nginx gate; the native <c>/auth/check</c> answers 200, 401 (not signed
/// in, with an <c>X-HomePort-Signin</c> link) or 403 (signed in, not allowed). Both accept any HTTP method, need no body
/// and run before authentication (see <see cref="ForwardAuthSetup.UseForwardAuth"/>), so they never set a cookie.
/// See docs/forward-auth.md.
/// </summary>
internal static class ForwardAuthEndpoints
{
    public const string SignInHeader = "X-HomePort-Signin";

    private static readonly string[] CompatPrefixes = ["/api/v2/auth", "/api/v2/organizr-auth"];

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
            : Results.NotFound());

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
        var data = new Dictionary<string, object?>
        {
            ["user"] = caller.Username,
            ["group"] = caller.GroupId,
            ["email"] = caller.StaleCookie ? "guest@guest.com" : caller.Email,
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
            headers["X-Organizr-Email"] = HeaderValue(caller.Email);
            headers["X-Organizr-Group"] = caller.GroupId.ToString(CultureInfo.InvariantCulture);
            AddRemoteHeaders(http, caller);
            return OrganizrResponse.Success(data, "User is authorized");
        }

        var redirect = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<ForwardAuthRedirectSettings>(ForwardAuthRedirectSettings.Section, cancellationToken);
        // The header only counts from a trusted proxy; anyone else could ask for a redirect answer.
        if (redirect.ForwardAuthRedirect || (Hosting.TrustedProxy.IsDirectPeer(http) && http.Request.Headers["X-Forwarded-Server"].ToString() == "traefik"))
        {
            // Organizr's "Traefik mode": an empty 401 whose Location points at the portal, with the page asked for.
            var target = Uri.TryCreate(redirect.ForwardAuthRedirectUrl?.Trim(), UriKind.Absolute, out var configured) && configured.Scheme is "http" or "https"
                ? configured.AbsoluteUri
                : SignInLinks.PortalBase(http) + "/";
            if (await SignInLinks.ReturnUrlAsync(http, null, cancellationToken) is { } returnUrl)
            {
                target += (target.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "return=" + Uri.EscapeDataString(returnUrl);
            }

            http.Response.Headers.Location = target;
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
        var threshold = await ThresholdAsync(http, query["group"].FirstOrDefault(), GroupLevels.AnySignedIn, cancellationToken);
        var caller = await ForwardAuthCaller.ResolveAsync(http, allowApiKey: false, cancellationToken);
        if (GroupLevels.Allows(caller.GroupId, threshold))
        {
            AddRemoteHeaders(http, caller);
            return Results.StatusCode(StatusCodes.Status200OK);
        }

        if (caller.UserId is not null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var signIn = SignInLinks.SignInUrl(http, await SignInLinks.ReturnUrlAsync(http, query["rd"].FirstOrDefault(), cancellationToken));
        if (query["redirect"].ToString() is "1" or "true")
        {
            // For proxies that pass the check's answer to the browser (Traefik forwardAuth, Caddy forward_auth).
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
    }

    /// <summary>
    /// A value safe for a response header: control characters dropped, and percent-encoded (RFC 3986) when it has
    /// anything outside printable ASCII, which servers refuse to send as is.
    /// </summary>
    internal static string HeaderValue(string? value)
    {
        var text = new string((value ?? string.Empty).Where(c => !char.IsControl(c)).ToArray());
        return text.All(c => c is >= ' ' and <= '~') ? text : Uri.EscapeDataString(text);
    }
}
