using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Portal;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using Microsoft.Net.Http.Headers;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// <c>GET &lt;PublicUrl&gt;/api/bar/apps?host=&lt;app host&gt;</c> (or <c>?path=&lt;prefix&gt;</c> for a path-mode app): the
/// app launcher of the HomePort bar (docs/gate.md). bar.js on a gated app's page fetches it with the browser's HomePort
/// cookie (same site, so SameSite=Lax sends it) and draws the tiles itself. For an app with its own host it answers only
/// a CORS request whose <c>Origin</c> is exactly that app's, with the bar on; for a path-mode app (HomePort's own
/// origin) only a same-origin request, without CORS headers. Everyone else gets a 403 without CORS headers, so no other
/// site can read it. The list is the portal menu's (<see cref="PortalMenu"/>): which tabs the caller sees, their names,
/// icons and categories, and how each opens. The addresses are never the menu's own: those have the caller's values
/// filled in (<c>{username}</c>, <c>{email}</c>, the raw <c>{komga}</c> cookie...). A tab is either its address as
/// stored, without variables, or a link to HomePort's <c>/tab/&lt;name&gt;</c>, which fills them in on HomePort's side
/// when it's opened. So the answer holds no ids, tokens, session, user name or email, and nothing a tab URL variable
/// would put there. Read-only.
/// </summary>
internal static class BarApps
{
    public const string Path = "/api/bar/apps";

    public static void MapBarAppsEndpoint(this IEndpointRouteBuilder app) => app.MapGet(Path, ServeAsync);

    private static async Task ServeAsync(HttpContext http, GateConfig gate, HomePortOptions options)
    {
        var response = http.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Vary = HeaderNames.Origin;
        var portal = SignInLinks.PortalBase(http);
        var origin = http.Request.Headers.Origin.ToString();
        string appAddress;
        Func<Uri, bool> isCurrent;
        if (http.Request.Query.ContainsKey("path"))
        {
            // Path mode: the app shares HomePort's origin, so only a same-origin request may ask (no CORS).
            var path = http.Request.Query["path"].ToString();
            if (!SameOrigin(http, origin, options.PublicUrl) ||
                gate.Routes.FirstOrDefault(route => route.InjectBar && string.Equals(route.PathPrefix, path, StringComparison.OrdinalIgnoreCase)) is not { } pathRoute)
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            appAddress = portal + pathRoute.PathPrefix + "/";
            isCurrent = url => url.AbsoluteUri.StartsWith(appAddress, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var host = GateSettings.NormalizeHostName(http.Request.Query["host"].ToString());
            if (AllowedOrigin(origin, gate, options.PublicUrl) is not { } allowed || allowed.Host != host)
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            response.Headers.AccessControlAllowOrigin = origin;
            response.Headers.AccessControlAllowCredentials = "true";
            appAddress = origin + "/";
            isCurrent = url => GateSettings.NormalizeHostName(url.IdnHost) == host;
        }

        var caller = CurrentUser.From(http);
        if (!caller.IsSignedIn)
        {
            await response.WriteAsJsonAsync(new SignedOut(false, SignInLinks.SignInUrl(http, appAddress)), http.RequestAborted);
            return;
        }

        var menu = await PortalMenu.GetAsync(http);
        await response.WriteAsJsonAsync(new SignedIn(true, portal + "/", portal + "/account", Groups(menu, portal, isCurrent)), http.RequestAborted);
    }

    /// <summary>
    /// A request HomePort's own origin made: the browser says so (<c>Sec-Fetch-Site: same-origin</c>), or its
    /// <c>Origin</c> is HomePort's. A same-origin GET usually carries no <c>Origin</c> at all.
    /// </summary>
    private static bool SameOrigin(HttpContext http, string origin, string? publicUrl) =>
        http.Request.Headers["Sec-Fetch-Site"].ToString() == "same-origin" ||
        (origin.Length > 0 && Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) &&
         string.Equals(origin, Hosting.SecurityHeaders.Origin(portal), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The gated app an <c>Origin</c> belongs to, when it's exactly the origin of a gated app with the bar on: HomePort's
    /// scheme and port (the gate serves its apps from the same address HomePort has) and the app's host. Null otherwise.
    /// </summary>
    internal static GateRoute? AllowedOrigin(string? origin, GateConfig gate, string? publicUrl)
    {
        if (string.IsNullOrEmpty(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            !Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) || uri.Scheme != portal.Scheme)
        {
            return null;
        }

        var host = GateSettings.NormalizeHostName(uri.IdnHost);
        return gate.Routes.FirstOrDefault(route => route.InjectBar && route.PathPrefix is null && route.Host == host) is { } route &&
               string.Equals(origin, OriginFor(route.Host, portal), StringComparison.Ordinal)
            ? route
            : null;
    }

    /// <summary>The origin of a gated app's pages: HomePort's scheme and port with the app's host.</summary>
    internal static string OriginFor(string host, Uri portal) =>
        portal.IsDefaultPort ? $"{portal.Scheme}://{host}" : $"{portal.Scheme}://{host}:{portal.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>The launcher's groups, as the portal header shows them.</summary>
    internal static List<BarGroup> Groups(PortalMenu menu, string portal, Func<Uri, bool> isCurrent) =>
        [.. menu.LauncherGroups.Select(group => new BarGroup(group.Heading, [.. group.Tabs.Select(tab => ToApp(tab, portal, isCurrent))]))];

    private static BarApp ToApp(MenuTab tab, string portal, Func<Uri, bool> isCurrent)
    {
        var stored = tab.Kind == TabKind.NewWindow ? StoredAddress(tab.Tab, portal) : null;
        var url = tab.Kind switch
        {
            // With variables, or anything that isn't a plain http(s) address: HomePort's tab route sends people there.
            TabKind.NewWindow => stored ?? portal + TabLink.Href(tab.Name),
            TabKind.AdminSettings => portal + "/admin",
            _ => portal + TabLink.Href(tab.Name),
        };
        var opens = tab.Kind != TabKind.NewWindow ? "portal" : tab.SameWindow ? "this-window" : "new-window";
        var current = stored is not null && isCurrent(new Uri(stored));
        return new BarApp(tab.Name, IconUrl(tab.Icon, portal), IconText(tab), url, opens, current);
    }

    /// <summary>
    /// A new-window tab's address as stored (the menu's choice of address, before any variable is filled in), made
    /// absolute on HomePort; null when it has a variable or isn't a safe http(s) address.
    /// </summary>
    internal static string? StoredAddress(Tab tab, string portal)
    {
        var raw = string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url;
        return TabUrls.Safe(raw) is { } safe && !safe.Contains('{', StringComparison.Ordinal) && !safe.Contains('}', StringComparison.Ordinal) &&
               Uri.TryCreate(new Uri(portal + "/"), safe, out var address) && address.Scheme is "http" or "https"
            ? address.AbsoluteUri
            : null;
    }

    /// <summary>An image icon as an absolute URL (uploads and the fallback live on HomePort); null for a font glyph or letters.</summary>
    private static string? IconUrl(TabIcon icon, string portal) =>
        icon.Glyph is null && icon.Text is null && icon.Url is { } url && Uri.TryCreate(new Uri(portal + "/"), url, out var absolute) &&
        absolute.Scheme is "http" or "https"
            ? absolute.AbsoluteUri
            : null;

    // Icon fonts aren't loaded on the app's page, so a glyph shows as the name's first letter.
    private static string IconText(MenuTab tab) =>
        tab.Icon.Text is { Length: > 0 } text ? text : tab.Name.Trim() is { Length: > 0 } name ? name[..1].ToUpperInvariant() : "?";

    internal sealed record SignedOut(
        [property: JsonPropertyName("signedIn")] bool IsSignedIn,
        [property: JsonPropertyName("signInUrl")] string SignInUrl);

    internal sealed record SignedIn(
        [property: JsonPropertyName("signedIn")] bool IsSignedIn,
        [property: JsonPropertyName("portal")] string Portal,
        [property: JsonPropertyName("account")] string Account,
        [property: JsonPropertyName("groups")] List<BarGroup> Groups);

    internal sealed record BarGroup(
        [property: JsonPropertyName("heading")] string? Heading,
        [property: JsonPropertyName("apps")] List<BarApp> Apps);

    /// <summary>One tile. <see cref="Opens"/> is <c>portal</c> (a HomePort page), <c>new-window</c> or <c>this-window</c>.</summary>
    internal sealed record BarApp(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("icon")] string? Icon,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("opens")] string Opens,
        [property: JsonPropertyName("current")] bool Current);
}
