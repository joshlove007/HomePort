using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Layout;
using HomePort.Web.Components.Portal;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Tabs;
using Microsoft.Net.Http.Headers;
using OwnWaters.UI.Theme;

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
/// would put there. Read-only, apart from <c>POST /api/bar/theme</c>, the bar's light/dark choice, which sets HomePort's
/// own theme cookie so the portal and every app's bar share it.
/// </summary>
internal static class BarApps
{
    public const string Path = "/api/bar/apps";

    public const string ThemePath = "/api/bar/theme";

    public static void MapBarAppsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, ServeAsync);
        app.MapPost(ThemePath, SetTheme);
    }

    private static async Task ServeAsync(HttpContext http, GateConfig gate, HomePortOptions options)
    {
        var response = http.Response;
        if (Authorize(http, gate, options) is not { } app)
        {
            return;
        }

        var caller = CurrentUser.From(http);
        if (!caller.IsSignedIn)
        {
            await response.WriteAsJsonAsync(new SignedOut(false, SignInLinks.SignInUrl(http, app.Address), ThemeCookie.From(http)), http.RequestAborted);
            return;
        }

        var portal = SignInLinks.PortalBase(http);
        var menu = await PortalMenu.GetAsync(http);
        var docks = await Dock.DockApps.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        await response.WriteAsJsonAsync(new SignedIn(true, portal + "/", portal + "/account", Groups(menu, portal, docks, app.IsCurrent))
        {
            // The tab the app was made for, when the person sees it: the top bar's title and icon. Several tabs may point at
            // the same host; this one is the app's own.
            Here = app.TabId is { } tabId && menu.Tabs.FirstOrDefault(tab => tab.Tab.Id == tabId) is { } own ? ToApp(own, portal, docks, app.IsCurrent) : null,
            Theme = ThemeCookie.From(http),
            Avatar = menu.Avatar is { } avatar && Uri.TryCreate(new Uri(portal + "/"), avatar, out var image) &&
                     image.Scheme is "http" or "https" ? image.AbsoluteUri : null,
            Admin = menu.Caller.Meets(GroupLevels.CoAdmin) ? portal + "/admin" : null,
        }, http.RequestAborted);
    }

    /// <summary>
    /// <c>POST ?host=|?path=&amp;theme=light|dark|system</c>: the bar's theme choice becomes HomePort's own
    /// (<see cref="ThemeCookie.Name"/>, as js/header.js writes it), for HomePort's pages and every app's bar. Only from a
    /// gated app's page with the bar on, like the list; nothing else changes.
    /// </summary>
    private static IResult SetTheme(HttpContext http, GateConfig gate, HomePortOptions options, string? theme)
    {
        if (Authorize(http, gate, options) is null)
        {
            return Results.Empty;
        }

        if (theme is not (ThemeChoice.Light or ThemeChoice.Dark or ThemeChoice.System))
        {
            return Results.BadRequest();
        }

        var cookie = new CookieOptions { Path = "/", SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax, Secure = http.Request.IsHttps, HttpOnly = false };
        if (theme == ThemeChoice.System)
        {
            http.Response.Cookies.Delete(ThemeCookie.Name, cookie);
        }
        else
        {
            cookie.MaxAge = TimeSpan.FromDays(365);
            http.Response.Cookies.Append(ThemeCookie.Name, theme, cookie);
        }

        return Results.NoContent();
    }

    /// <summary>The gated app asking, by its <c>?host=</c> or <c>?path=</c>, with the response's CORS headers set.</summary>
    private sealed record Asker(string Address, Func<Uri, bool> IsCurrent, int? TabId);

    /// <summary>
    /// Which app is asking: a CORS request whose <c>Origin</c> is exactly a gated app with the bar on, naming that app's
    /// host, or for a path-mode app a same-origin request. Anything else gets a 403 without CORS headers (null).
    /// </summary>
    private static Asker? Authorize(HttpContext http, GateConfig gate, HomePortOptions options)
    {
        var response = http.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Vary = HeaderNames.Origin;
        var portal = SignInLinks.PortalBase(http);
        var origin = http.Request.Headers.Origin.ToString();
        if (http.Request.Query.ContainsKey("path"))
        {
            // Path mode: the app shares HomePort's origin, so only a same-origin request may ask (no CORS).
            var path = http.Request.Query["path"].ToString();
            if (!SameOrigin(http, origin, options.Address.PublicUrlFor(http)) ||
                gate.Routes.FirstOrDefault(route => route.InjectBar && string.Equals(route.PathPrefix, path, StringComparison.OrdinalIgnoreCase)) is not { } pathRoute)
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return null;
            }

            var appAddress = portal + pathRoute.PathPrefix + "/";
            return new Asker(appAddress, url => url.AbsoluteUri.StartsWith(appAddress, StringComparison.OrdinalIgnoreCase), pathRoute.TabId);
        }

        var host = GateSettings.NormalizeHostName(http.Request.Query["host"].ToString());
        if (AllowedOrigin(origin, gate, options.Address.PublicUrlFor(http)) is not { } allowed || allowed.Host != host)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }

        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.AccessControlAllowCredentials = "true";
        return new Asker(origin + "/", url => GateSettings.NormalizeHostName(url.HostName()) == host, allowed.TabId);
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
    /// scheme, the port its apps are on (<see cref="GateConfig.AppsAt(Uri)"/>) and the app's host. Null otherwise.
    /// </summary>
    internal static GateRoute? AllowedOrigin(string? origin, GateConfig gate, string? publicUrl)
    {
        if (string.IsNullOrEmpty(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            !Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) || uri.Scheme != portal.Scheme)
        {
            return null;
        }

        var host = GateSettings.NormalizeHostName(uri.HostName());
        return gate.Routes.FirstOrDefault(route => route.InjectBar && route.PathPrefix is null && route.Host == host) is { } route &&
               string.Equals(origin, OriginFor(route.Host, gate.AppsAt(portal)), StringComparison.Ordinal)
            ? route
            : null;
    }

    /// <summary>The origin of a gated app's pages: the scheme and port of <paramref name="apps"/> (<see cref="GateConfig.AppsAt(Uri)"/>) with the app's host.</summary>
    internal static string OriginFor(string host, Uri apps) =>
        apps.IsDefaultPort ? $"{apps.Scheme}://{host}" : $"{apps.Scheme}://{host}:{apps.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>The launcher's groups, as the portal header shows them.</summary>
    internal static List<BarGroup> Groups(PortalMenu menu, string portal, Dock.DockApps docks, Func<Uri, bool> isCurrent) =>
        [.. menu.LauncherGroups.Select(group => new BarGroup(group.Heading, [.. group.Tabs.Select(tab => ToApp(tab, portal, docks, isCurrent))]))];

    private static BarApp ToApp(MenuTab tab, string portal, Dock.DockApps docks, Func<Uri, bool> isCurrent)
    {
        var stored = tab.Kind == TabKind.NewWindow ? StoredAddress(tab.Tab, portal) : null;
        var url = tab.Kind switch
        {
            // With variables, or anything that isn't a plain http(s) address: HomePort's tab route sends people there.
            TabKind.NewWindow => docks.Outside(stored) ?? portal + TabLink.Href(tab.Name),
            TabKind.AdminSettings => portal + "/admin",
            _ => portal + TabLink.Href(tab.Name),
        };
        var opens = tab.Kind != TabKind.NewWindow ? "portal" : tab.SameWindow ? "this-window" : "new-window";
        var current = stored is not null && isCurrent(new Uri(stored));
        var glyph = tab.Icon.Glyph is { } font ? IconGlyphPaths.For(font) : null;
        return new BarApp(tab.Name, IconUrl(tab.Icon, portal), IconText(tab), url, opens, current) { Glyph = glyph };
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

    // Icon fonts aren't loaded on the app's page: a glyph comes as its outline (Glyph), or the name's first letter.
    private static string IconText(MenuTab tab) =>
        tab.Icon.Text is { Length: > 0 } text ? text : tab.Name.Trim() is { Length: > 0 } name ? name[..1].ToUpperInvariant() : "?";

    internal sealed record SignedOut(
        [property: JsonPropertyName("signedIn")] bool IsSignedIn,
        [property: JsonPropertyName("signInUrl")] string SignInUrl,
        [property: JsonPropertyName("theme")] string Theme);

    /// <summary>
    /// The launcher's answer for someone signed in. <see cref="Theme"/> is HomePort's light/dark choice; <see cref="Avatar"/>
    /// their profile picture's address; <see cref="Admin"/> the settings page, for Co-Admins and Admins only.
    /// </summary>
    internal sealed record SignedIn(
        [property: JsonPropertyName("signedIn")] bool IsSignedIn,
        [property: JsonPropertyName("portal")] string Portal,
        [property: JsonPropertyName("account")] string Account,
        [property: JsonPropertyName("groups")] List<BarGroup> Groups)
    {
        [JsonPropertyName("theme")]
        public string Theme { get; init; } = ThemeChoice.System;

        [JsonPropertyName("avatar")]
        public string? Avatar { get; init; }

        [JsonPropertyName("admin")]
        public string? Admin { get; init; }

        [JsonPropertyName("here")]
        public BarApp? Here { get; init; }
    }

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
        [property: JsonPropertyName("current")] bool Current)
    {
        /// <summary>A font icon's outline (SVG path data in <see cref="IconGlyphPaths.ViewBox"/>), drawn by the bar itself.</summary>
        [JsonPropertyName("glyph")]
        public string? Glyph { get; init; }
    }
}
