using HomePort.Web.Hosting;

namespace HomePort.Web.Compat;

/// <summary>
/// HomePort's stand-in for Organizr's form key on POST routes marked FK (docs/spec/api/index.md: "HomePort may implement
/// any CSRF scheme for its own UI but MUST accept the API key in place of it"). A browser POST must come from HomePort's
/// own origin; requests without browser origin headers (scripts using the API key, curl) pass. The session cookie is
/// SameSite=Lax as well, so other sites can't send it with a POST in the first place.
/// </summary>
internal static class CompatFormKey
{
    /// <summary>
    /// Refuses a browser request from another origin with Organizr's 401 envelope. Put it on POST routes and on GET
    /// routes that change something (logout), since another site can trigger those with a link or an image.
    /// </summary>
    public static TBuilder RequireCompatFormKey<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter((context, next) =>
            IsSameOrigin(context.HttpContext.Request)
                ? next(context)
                : ValueTask.FromResult<object?>(NotAuthorized(context.HttpContext.Request)));

    /// <summary>Organizr's answer to a route the caller may not use.</summary>
    internal static IResult NotAuthorized(HttpRequest request) =>
        OrganizrResponse.Error($"Not authorized for current Route: {request.PathBase}{request.Path}", StatusCodes.Status401Unauthorized);

    internal static bool IsSameOrigin(HttpRequest request)
    {
        // "same-site" is a sibling subdomain, which is exactly what a shared cookie domain would let in.
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite is "cross-site" or "same-site")
        {
            return false;
        }

        // Origin is scheme://host[:port]; all three have to match the request, so http://portal can't post to https://portal.
        var origin = request.Headers.Origin.ToString();
        return origin.Length == 0 ||
               (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                string.Equals(uri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(HostNames.Ascii(uri.Host), request.HostName(), StringComparison.OrdinalIgnoreCase) &&
                uri.Port == (request.Host.Port ?? (request.IsHttps ? 443 : 80)));
    }
}
