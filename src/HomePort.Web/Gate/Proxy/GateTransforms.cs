using HomePort.Web.Auth;
using HomePort.Web.Sso.Jellyfin;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// What the gate changes on the way to and from an app, for every gate route: drops HomePort's own cookies and any
/// identity headers the browser sent, names the allowed user in <c>Remote-User</c>, <c>Remote-Email</c> and
/// <c>Remote-Groups</c> (encoded like forward auth), passes the real client address, and keeps gated responses out of
/// shared caches. <c>X-Forwarded-For/-Proto/-Host</c> come from YARP's own transform (set, never appended).
/// </summary>
internal sealed class GateTransforms : ITransformProvider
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
    }

    private static ValueTask TransformRequestAsync(RequestTransformContext context)
    {
        var http = context.HttpContext;
        var headers = context.ProxyRequest.Headers;
        foreach (var name in http.Request.Headers.Keys)
        {
            if (DroppedHeaders.Contains(name) || IdentityHeaderPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                headers.Remove(name);
            }
        }

        if (http.Connection.RemoteIpAddress is { } client)
        {
            headers.TryAddWithoutValidation("X-Real-IP", (client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client).ToString());
        }

        headers.Remove(HeaderNames.Cookie);
        var route = GateMiddleware.Route(http);
        if (KeptCookies(http.Request.Headers.Cookie, route?.PassPortalCookies == true) is { Length: > 0 } cookies)
        {
            headers.TryAddWithoutValidation(HeaderNames.Cookie, cookies);
        }

        if (GateMiddleware.Identity(http) is { } identity)
        {
            headers.TryAddWithoutValidation("Remote-User", ForwardAuthEndpoints.HeaderValue(identity.Username));
            headers.TryAddWithoutValidation("Remote-Email", ForwardAuthEndpoints.HeaderValue(identity.Email));
            headers.TryAddWithoutValidation("Remote-Groups", ForwardAuthEndpoints.HeaderValue(identity.GroupName));
        }

        return ValueTask.CompletedTask;
    }

    private static ValueTask TransformResponseAsync(ResponseTransformContext context)
    {
        var response = context.HttpContext.Response;
        if (context.ProxyResponse is not null && GateMiddleware.IsPrivate(context.HttpContext) &&
            !response.Headers.CacheControl.ToString().Contains("no-store", StringComparison.OrdinalIgnoreCase))
        {
            response.Headers.CacheControl = "private, no-cache";
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The request's cookies without HomePort's own: the session, the Organizr-compatible token, the SSO cookies it sets
    /// for other apps, and the gate's host cookie. With <paramref name="passPortalCookies"/> only the gate's cookie goes.
    /// </summary>
    internal static string KeptCookies(IEnumerable<string?> cookieHeaders, bool passPortalCookies)
    {
        var kept = new List<string>();
        foreach (var header in cookieHeaders)
        {
            foreach (var pair in (header ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var name = pair.Split('=', 2)[0].Trim();
                if (name == GateHandshake.HostCookie || name == GateHandshake.StateCookie ||
                    (!passPortalCookies && IsPortalCookie(name)))
                {
                    continue;
                }

                kept.Add(pair);
            }
        }

        return string.Join("; ", kept);
    }

    private static bool IsPortalCookie(string name) =>
        name.StartsWith("homeport_", StringComparison.Ordinal) ||
        name.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal) ||
        name == AuthSetup.CookieName ||
        name == JellyfinSso.CredentialsCookie ||
        name == HomePort.Integrations.Seerr.SeerrClient.SessionCookie;
}
