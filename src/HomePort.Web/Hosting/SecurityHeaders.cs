namespace HomePort.Web.Hosting;

internal static class SecurityHeaders
{
    public const string PermissionsPolicyHeader = "Permissions-Policy";

    /// <summary>Powerful browser features HomePort's own pages never use; switched off on every response by default.</summary>
    internal static readonly string[] RestrictedFeatures = ["camera", "microphone", "display-capture", "geolocation", "payment", "usb"];

    internal static readonly string DefaultPermissionsPolicy = BuildPermissionsPolicy([]);

    /// <summary>
    /// The Permissions-Policy header. A page can only hand a feature to an iframe (its <c>allow</c> attribute) if the
    /// page's own policy allows the iframe's origin, so the tab shell passes each iframe tab's origin with the features
    /// its <c>allow</c> attribute grants, and each restricted feature lists only the origins of the tabs that get it:
    /// <c>camera=(self "https://app.example")</c>. A feature no tab gets stays <c>()</c> (off).
    /// </summary>
    internal static string BuildPermissionsPolicy(IEnumerable<(string Origin, IReadOnlyCollection<string> Features)> frames)
    {
        var list = frames.ToList();
        return string.Join(", ", RestrictedFeatures.Select(feature =>
        {
            var origins = list.Where(frame => frame.Features.Contains(feature, StringComparer.OrdinalIgnoreCase))
                .Select(frame => frame.Origin)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return origins.Count == 0
                ? $"{feature}=()"
                : $"{feature}=({string.Join(' ', ["self", .. origins.Select(origin => $"\"{origin}\"")])})";
        }));
    }

    /// <summary>
    /// Builds the Content-Security-Policy. Scripts, styles and connections stay on HomePort's own origin (MudBlazor needs
    /// inline styles). Images may come from anywhere because tabs show their apps' icons. Frames may too, unless
    /// <paramref name="frameSources"/> lists the only origins the page may frame (the portal's <c>frameSources</c> setting).
    /// </summary>
    internal static string BuildContentSecurityPolicy(IEnumerable<string> frameAncestors, IEnumerable<string>? frameSources = null)
    {
        var ancestors = string.Join(' ', ["'self'", .. frameAncestors.Select(NormalizeOrigin)]);
        var frames = frameSources is null
            ? "'self' http: https:"
            : string.Join(' ', ["'self'", .. frameSources.Select(NormalizeOrigin).Distinct(StringComparer.OrdinalIgnoreCase)]);
        return "default-src 'self'; " +
               "script-src 'self'; " +
               "style-src 'self' 'unsafe-inline'; " +
               "img-src 'self' data: blob: http: https:; " +
               "font-src 'self' data:; " +
               "connect-src 'self'; " +
               $"frame-src {frames}; " +
               "form-action 'self'; " +
               // Blazor needs <base href="/">; 'self' still stops injected markup from pointing it elsewhere.
               "base-uri 'self'; " +
               "object-src 'none'; " +
               $"frame-ancestors {ancestors}";
    }

    /// <summary>Accepts only a bare http(s) origin so configuration can't inject other CSP directives.</summary>
    internal static string NormalizeOrigin(string value) =>
        TryNormalizeOrigin(value, out var origin)
            ? origin
            : throw new InvalidOperationException(
                $"'{value}' in {HomePortOptions.SectionName}:FrameAncestors must be an origin like https://homepage.example.com");

    /// <summary>A bare http(s) origin (<c>https://host[:port]</c>, nothing after it but an optional <c>/</c>), normalized.</summary>
    internal static bool TryNormalizeOrigin(string? value, out string origin)
    {
        origin = string.Empty;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            uri.PathAndQuery != "/" || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.Authority.Any(c => char.IsWhiteSpace(c) || c is ';' or ',' or '\'' or '"'))
        {
            return false;
        }

        origin = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    internal static IApplicationBuilder UseHomePortSecurityHeaders(this IApplicationBuilder app, HomePortOptions options)
    {
        var csp = BuildContentSecurityPolicy(options.FrameAncestors);
        var allowFramingElsewhere = options.FrameAncestors.Count > 0;

        return app.Use((context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = csp;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers[PermissionsPolicyHeader] = DefaultPermissionsPolicy;
            // X-Frame-Options can't express a list of origins, so only send it when framing is limited to HomePort itself.
            if (!allowFramingElsewhere)
            {
                headers.XFrameOptions = "SAMEORIGIN";
            }

            return next(context);
        });
    }
}
