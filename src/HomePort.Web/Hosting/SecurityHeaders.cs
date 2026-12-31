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
                .Select(frame => TryNormalizeOrigin(frame.Origin, out var origin) ? origin : null)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return origins.Count == 0
                ? $"{feature}=()"
                : $"{feature}=({string.Join(' ', ["self", .. origins.Select(origin => $"\"{origin}\"")])})";
        }));
    }

    /// <summary>
    /// Builds the Content-Security-Policy. Scripts, styles and connections stay on HomePort's own origin (MudBlazor needs
    /// inline styles), apart from the exact <paramref name="connectSources"/> a page reads from. Images may come from
    /// anywhere because tabs show their apps' icons. Frames may too, unless <paramref name="frameSources"/> lists the only
    /// origins the page may frame (the portal's <c>frameSources</c> setting).
    /// </summary>
    internal static string BuildContentSecurityPolicy(IEnumerable<string> frameAncestors, IEnumerable<string>? frameSources = null, bool topLevelOnly = false,
        IEnumerable<string>? connectSources = null)
    {
        // Only a page that reads a docked app's status (protocol §8.4) gets that app's exact origin, never a wildcard.
        var connect = string.Join(' ', ["'self'", .. ValidOrigins(connectSources ?? [])]);
        var ancestors = topLevelOnly ? "'none'" : string.Join(' ', ["'self'", .. frameAncestors.Select(NormalizeOrigin)]);
        var frames = frameSources is null
            ? "'self' http: https:"
            : string.Join(' ', ["'self'", .. ValidOrigins(frameSources)]);
        return "default-src 'self'; " +
               "script-src 'self'; " +
               "style-src 'self' 'unsafe-inline'; " +
               "img-src 'self' data: blob: http: https:; " +
               "font-src 'self' data:; " +
               $"connect-src {connect}; " +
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

        origin = Origin(uri);
        return origin.All(char.IsAscii);
    }

    /// <summary>
    /// <c>scheme://host[:port]</c> of <paramref name="uri"/> as it may appear in a header: the host in ASCII (punycode),
    /// never a user name or password, the port only when it isn't the scheme's default.
    /// </summary>
    internal static string Origin(Uri uri)
    {
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.HostName();
        return uri.IsDefaultPort
            ? $"{uri.Scheme}://{host}".ToLowerInvariant()
            : $"{uri.Scheme}://{host}:{uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}".ToLowerInvariant();
    }

    /// <summary>The entries that are origins, normalized; anything else (a tab address that can't be one) is left out.</summary>
    private static IEnumerable<string> ValidOrigins(IEnumerable<string> values) =>
        values.Select(value => TryNormalizeOrigin(value, out var origin) ? origin : null).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Pages that are never shown inside another page, not even HomePort's own: approving an agent's plan or a Logbook
    /// source, where a frame could dress up what the Admin sees or clicks.
    /// </summary>
    internal static readonly string[] TopLevelOnlyPaths = ["/admin/plans", "/admin/logbook"];

    private static readonly string[] CredentialPaths =
    [
        "/signin", "/account/security", "/oidc", "/signout", "/sso/plex/continue", "/admin",
        "/api/v2/login", "/api/v2/oidc", "/api/v2/2fa", "/api/v2/users/recover",
    ];

    internal static bool IsTopLevelOnly(PathString path) =>
        TopLevelOnlyPaths.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));

    internal static bool IsCredentialPath(PathString path) =>
        CredentialPaths.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));

    internal static string CredentialCsp(IEnumerable<string> ancestors, IEnumerable<string>? connectSources = null)
    {
        var configured = ancestors.Select(NormalizeOrigin).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return BuildContentSecurityPolicy([], topLevelOnly: true, connectSources: connectSources).Replace("frame-ancestors 'none'",
            "frame-ancestors " + (configured.Count == 0 ? "'none'" : string.Join(' ', configured)), StringComparison.Ordinal);
    }

    internal static IApplicationBuilder UseHomePortSecurityHeaders(this IApplicationBuilder app, HomePortOptions options)
    {
        var topLevelCsp = BuildContentSecurityPolicy([], topLevelOnly: true);
        // A Compose value that isn't an origin stops startup, also when a saved one is used instead: going back to it later
        // would fail every request.
        _ = BuildContentSecurityPolicy([.. options.Compose.FrameAncestors ?? []]);
        // Built again when the sites change.
        var built = Build(options.Address);

        return app.Use((context, next) =>
        {
            var policies = Volatile.Read(ref built);
            if (!ReferenceEquals(policies.Address, options.Address))
            {
                policies = Build(options.Address);
                Volatile.Write(ref built, policies);
            }

            var (_, csp, credentialCsp, allowFramingElsewhere) = policies;
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = csp;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers[PermissionsPolicyHeader] = DefaultPermissionsPolicy;
            // X-Frame-Options can't express a list of origins, so only send it when framing is limited to HomePort itself.
            if (IsTopLevelOnly(context.Request.Path))
            {
                headers.ContentSecurityPolicy = topLevelCsp;
                headers.XFrameOptions = "DENY";
            }
            else if (IsCredentialPath(context.Request.Path))
            {
                headers.ContentSecurityPolicy = credentialCsp;
                if (!allowFramingElsewhere)
                {
                    headers.XFrameOptions = "DENY";
                }
            }
            else if (!allowFramingElsewhere)
            {
                headers.XFrameOptions = "SAMEORIGIN";
            }

            // Isolation from sibling sites (the Dock spec §13.3): no document.domain scripting with a same-site
            // page, no other window holding on to HomePort's, and HomePort's files only for itself (ResourcePolicy).
            headers[OriginAgentClusterHeader] = "?1";
            headers[OpenerPolicyHeader] = OpenerPolicy;
            headers[ResourcePolicyHeader] = ResourcePolicy(context.Request.Path);
            // Report-only first: the browser console lists what would break before it's enforced.
            headers[TrustedTypesReportOnlyHeader] = TrustedTypesReportOnly;
            return next(context);
        });

        static Policies Build(Address.AddressSnapshot address) =>
            new(address, BuildContentSecurityPolicy(address.FrameAncestors), CredentialCsp(address.FrameAncestors), address.FrameAncestors.Count > 0);
    }

    private sealed record Policies(Address.AddressSnapshot Address, string Csp, string CredentialCsp, bool AllowFramingElsewhere);

    public const string OriginAgentClusterHeader = "Origin-Agent-Cluster";
    public const string OpenerPolicyHeader = "Cross-Origin-Opener-Policy";
    public const string ResourcePolicyHeader = "Cross-Origin-Resource-Policy";
    public const string TrustedTypesReportOnlyHeader = "Content-Security-Policy-Report-Only";

    internal const string OpenerPolicy = "same-origin";

    /// <summary>
    /// The opener policy of the portal page that frames apps. With <c>same-origin</c> a browser forces <c>noopener</c> on
    /// every window a cross-origin frame opens, so <c>window.open</c> returns null there and apps that sign in through a
    /// popup they keep a handle on (Seerr's "Sign in with Plex", OAuth popups) would break inside HomePort. This still
    /// stops other sites' windows from holding on to HomePort's.
    /// </summary>
    internal const string FramingPageOpenerPolicy = "same-origin-allow-popups";

    internal const string TrustedTypesReportOnly = "require-trusted-types-for 'script'";

    // Pictures other documents show: a gated app's page on a sibling host (the HomePort button's tab icons) and custom
    // HTML blocks, whose sandboxed documents have an opaque origin that not even same-site matches. Nothing secret.
    private static readonly string[] PublicImagePrefixes = ["/images", "/icons"];
    private static readonly string[] PublicImageFiles = ["/homeport-logo.svg", "/favicon.ico"];

    // The installable app's files, for HomePort's own site.
    private static readonly string[] SiteFiles = ["/pwa", "/manifest.webmanifest"];

    /// <summary>The Cross-Origin-Resource-Policy for <paramref name="path"/>: <c>same-origin</c> unless it's a file listed above.</summary>
    internal static string ResourcePolicy(PathString path) =>
        PublicImagePrefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) ||
        PublicImageFiles.Any(file => path.Equals(file, StringComparison.OrdinalIgnoreCase))
            ? "cross-origin"
            : SiteFiles.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) ? "same-site" : "same-origin";
}
