using System.Text;
using Microsoft.AspNetCore.Routing.Patterns;
using Yarp.ReverseProxy.Model;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Names for apps HomePort gives an address of their own (docs/gate.md "HomePort bar and app addresses"): the slug made
/// from a tab's name (<c>Home Assistant</c> is <c>home-assistant</c>), and the first path segments HomePort itself uses,
/// which a path-mode app may never take.
/// </summary>
internal static class AppSlugs
{
    public const int MaxLength = 40;

    /// <summary>Where a path-mode app goes when its own slug is one of HomePort's: <c>/apps/&lt;slug&gt;</c>.</summary>
    public const string FallbackSegment = "apps";

    /// <summary>
    /// HomePort's own first segments, whether or not an endpoint for them exists today (some are only static files, or
    /// added by a plugin or a later version). Endpoints and wwwroot add theirs on top (<see cref="Reserved"/>).
    /// </summary>
    private static readonly string[] Fixed =
    [
        "admin", "api", "account", "signin", "signout", "signup", "register", "gate", "status", "healthz", "_framework",
        "_content", "_blazor", "css", "js", "images", "icons", "fonts", "pwa", "bar", ".homeport", ".well-known", "plugins",
        "tab", "tabs", "homepage", "bookmarks", "auth", "sso", "oidc", "invite", "invites", "recover", "reset", "logout",
        "login", "offline", "manifest.webmanifest", "favicon.ico", "robots.txt", "sw.js", "app.css", "homeport-logo.svg",
        "error", "not-found", "test", "chat", "speedtest", "backups", "audit", "avatars", FallbackSegment,
    ];

    /// <summary>The slug of a tab name: lower-case ASCII letters, digits and single hyphens, at most 40; <c>app</c> when nothing is left.</summary>
    public static string For(string? name)
    {
        var folded = (name ?? string.Empty).Normalize(NormalizationForm.FormD);
        var slug = new StringBuilder();
        foreach (var c in folded)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                slug.Append(char.ToLowerInvariant(c));
            }
            else if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                // An accent of the letter before it (é is e + ´).
            }
            else if (slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        var text = slug.ToString().Trim('-');
        text = text.Length > MaxLength ? text[..MaxLength].TrimEnd('-') : text;
        return text.Length == 0 ? "app" : text;
    }

    /// <summary>A name an admin typed for an app's subdomain is already a slug (and isn't the wildcard probe's).</summary>
    public static bool IsName(string? name) =>
        name is { Length: > 0 and <= MaxLength } && For(name) == name && !name.StartsWith("hp-probe-", StringComparison.Ordinal);

    /// <summary>
    /// Every first path segment HomePort answers itself (lower case): the fixed list, the literal first segment of each of
    /// its endpoints (the gate's own proxy routes left out) and each top-level name in wwwroot.
    /// </summary>
    public static HashSet<string> Reserved(IServiceProvider services)
    {
        var reserved = new HashSet<string>(Fixed, StringComparer.OrdinalIgnoreCase);
        if (services.GetService<EndpointDataSource>() is { } endpoints)
        {
            foreach (var endpoint in endpoints.Endpoints.OfType<RouteEndpoint>())
            {
                if (endpoint.Metadata.GetMetadata<RouteModel>() is null &&
                    endpoint.RoutePattern.PathSegments is [{ Parts: [RoutePatternLiteralPart literal] }, ..])
                {
                    reserved.Add(literal.Content);
                }
            }
        }

        if (services.GetService<IWebHostEnvironment>()?.WebRootFileProvider is { } files)
        {
            foreach (var entry in files.GetDirectoryContents(string.Empty))
            {
                reserved.Add(entry.Name);
            }
        }

        return reserved;
    }

    /// <summary>The first segment of a path such as <c>/jellyfin/web</c> (<c>jellyfin</c>), or empty.</summary>
    public static string FirstSegment(string path) => path.TrimStart('/').Split('/', 2)[0];
}
