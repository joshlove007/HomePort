using System.Text.Json.Serialization;
using HomePort.Web.Auth;
using HomePort.Web.Components.Portal;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using Microsoft.Net.Http.Headers;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// <c>GET &lt;PublicUrl&gt;/api/bar/apps?host=&lt;app host&gt;</c>: the app launcher of the HomePort bar (docs/gate.md). bar.js
/// on a gated app's page fetches it with the browser's HomePort cookie (same site, so SameSite=Lax sends it) and draws
/// the tiles itself. It answers only a CORS request whose <c>Origin</c> is exactly a gated app with the bar on, and only
/// for that app's own host; everyone else gets a 403 without CORS headers, so no other site can read it. The list is the
/// portal menu's (<see cref="PortalMenu"/>): names, icons, where each tab opens and the categories. Nothing that names
/// the session or the account (no ids, tokens, user name or email). Read-only.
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
        var host = GateSettings.NormalizeHostName(http.Request.Query["host"].ToString());
        var origin = http.Request.Headers.Origin.ToString();
        if (AllowedOrigin(origin, gate, options.PublicUrl) is not { } allowed || allowed.Host != host)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.AccessControlAllowCredentials = "true";

        var portal = SignInLinks.PortalBase(http);
        var caller = CurrentUser.From(http);
        if (!caller.IsSignedIn)
        {
            await response.WriteAsJsonAsync(new SignedOut(false, SignInLinks.SignInUrl(http, origin + "/")), http.RequestAborted);
            return;
        }

        var menu = await PortalMenu.GetAsync(http);
        await response.WriteAsJsonAsync(new SignedIn(true, portal + "/", portal + "/account", Groups(menu, portal, host)), http.RequestAborted);
    }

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
        return gate.Routes.FirstOrDefault(route => route.InjectBar && route.Host == host) is { } route &&
               string.Equals(origin, OriginFor(route.Host, portal), StringComparison.Ordinal)
            ? route
            : null;
    }

    /// <summary>The origin of a gated app's pages: HomePort's scheme and port with the app's host.</summary>
    internal static string OriginFor(string host, Uri portal) =>
        portal.IsDefaultPort ? $"{portal.Scheme}://{host}" : $"{portal.Scheme}://{host}:{portal.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>The launcher's groups, as the portal header shows them.</summary>
    internal static List<BarGroup> Groups(PortalMenu menu, string portal, string currentHost) =>
        [.. menu.LauncherGroups.Select(group => new BarGroup(group.Heading, [.. group.Tabs.Select(tab => ToApp(tab, portal, currentHost))]))];

    private static BarApp ToApp(MenuTab tab, string portal, string currentHost)
    {
        var (url, opens) = tab switch
        {
            { Kind: TabKind.NewWindow, SameWindow: true } => (tab.Url!, "this-window"),
            { Kind: TabKind.NewWindow } => (tab.Url!, "new-window"),
            { Kind: TabKind.AdminSettings } => (portal + "/admin", "portal"),
            _ => (portal + TabLink.Href(tab.Name), "portal"),
        };
        var current = Uri.TryCreate(tab.Url, UriKind.Absolute, out var address) && GateSettings.NormalizeHostName(address.IdnHost) == currentHost;
        return new BarApp(tab.Name, IconUrl(tab.Icon, portal), IconText(tab), url, opens, current);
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
