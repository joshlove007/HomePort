namespace HomePort.Web.Hosting;

internal static class SecurityHeaders
{
    public const string PermissionsPolicyHeader = "Permissions-Policy";

    /// <summary>Powerful browser features HomePort's own pages never use; switched off on every response by default.</summary>
    internal static readonly string[] RestrictedFeatures = ["camera", "microphone", "geolocation", "payment", "usb"];

    internal static readonly string DefaultPermissionsPolicy = BuildPermissionsPolicy([], []);

    /// <summary>
    /// The Permissions-Policy header. A page can only hand a feature to an iframe (its <c>allow</c> attribute) if the
    /// page's own policy allows the iframe's origin, so the tab shell passes the features in <c>iframeAllow</c> and its
    /// tabs' origins: <c>camera=(self "https://app.example")</c>. Every other restricted feature stays <c>()</c> (off).
    /// </summary>
    internal static string BuildPermissionsPolicy(IReadOnlyCollection<string> delegatedFeatures, IEnumerable<string> frameOrigins)
    {
        var allowList = string.Join(' ', ["self", .. frameOrigins.Distinct(StringComparer.OrdinalIgnoreCase).Select(origin => $"\"{origin}\"")]);
        return string.Join(", ", RestrictedFeatures.Select(feature =>
            delegatedFeatures.Contains(feature, StringComparer.OrdinalIgnoreCase) ? $"{feature}=({allowList})" : $"{feature}=()"));
    }

    /// <summary>
    /// Builds the Content-Security-Policy. Scripts, styles and connections stay on HomePort's own origin (MudBlazor needs
    /// inline styles). Frames and images may come from anywhere because tabs embed other apps and show their icons.
    /// </summary>
    internal static string BuildContentSecurityPolicy(IEnumerable<string> frameAncestors)
    {
        var ancestors = string.Join(' ', ["'self'", .. frameAncestors.Select(NormalizeOrigin)]);
        return "default-src 'self'; " +
               "script-src 'self'; " +
               "style-src 'self' 'unsafe-inline'; " +
               "img-src 'self' data: blob: http: https:; " +
               "font-src 'self' data:; " +
               "connect-src 'self'; " +
               "frame-src 'self' http: https:; " +
               "form-action 'self'; " +
               // Blazor needs <base href="/">; 'self' still stops injected markup from pointing it elsewhere.
               "base-uri 'self'; " +
               "object-src 'none'; " +
               $"frame-ancestors {ancestors}";
    }

    /// <summary>Accepts only a bare http(s) origin so configuration can't inject other CSP directives.</summary>
    internal static string NormalizeOrigin(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            uri.PathAndQuery != "/" || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException(
                $"'{value}' in {HomePortOptions.SectionName}:FrameAncestors must be an origin like https://homepage.example.com");
        }

        return uri.GetLeftPart(UriPartial.Authority);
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
