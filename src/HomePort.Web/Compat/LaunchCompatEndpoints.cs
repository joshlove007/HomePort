using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Settings;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>The bootstrap and liveness routes of docs/spec/api/misc.md: <c>/api/v2</c>, <c>/status</c>, <c>/launch</c> and <c>/ping</c>. No sign-in needed.</summary>
internal static class LaunchCompatEndpoints
{
    public static RouteGroupBuilder MapLaunchCompat(this RouteGroupBuilder api)
    {
        // Organizr answers with this absolute path whatever the base path (a quirk the spec keeps).
        api.MapGet("/", () => Results.Redirect(CompatEndpoints.BasePath + "/status"));
        api.MapGet("/ping", () => OrganizrResponse.Success("pong"));
        api.MapGet("/status", StatusAsync);
        api.MapGet("/launch", LaunchAsync);
        return api;
    }

    /// <summary>HomePort counts as set up once it has an account; before that the next step is the first-run setup or an import.</summary>
    private static Task<bool> IsConfiguredAsync(HomePortDb db, CancellationToken cancellationToken) => db.Users.AnyAsync(cancellationToken);

    private static async Task<IResult> StatusAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var configured = await IsConfiguredAsync(db, cancellationToken);
        return OrganizrResponse.Success(new Dictionary<string, object?>
        {
            ["writable"] = true,
            ["minVersion"] = true,
            ["os"] = OperatingSystem.IsWindows() ? "win" : "*nix",
            ["userConfigPathExists"] = configured,
            ["action"] = configured ? "launch" : "wizard",
        });
    }

    private static async Task<IResult> LaunchAsync(HttpContext http, HomePortDb db, SettingsStore settings, TimeProvider time, CancellationToken cancellationToken)
    {
        var caller = CompatCaller.From(http);
        var config = new LaunchConfig(await ConfigView.ReadAsync(db, cancellationToken), caller);
        var configured = await IsConfiguredAsync(db, cancellationToken);
        // Admins are warned about client secrets running out; nobody else learns when they do. PHP sends an empty map as [].
        var expiring = caller.Meets(GroupLevels.CoAdmin)
            ? OidcExpiry.ForLaunch(await OidcConfig.LoadAsync(settings, cancellationToken), time.GetUtcNow().UtcDateTime)
            : new Dictionary<string, object>();
        object secretExpiry = expiring.Count > 0 ? expiring : Array.Empty<object>();

        var visible = configured ? await VisibleTabsAsync(db, config, cancellationToken) : null;
        return OrganizrResponse.Success(new Dictionary<string, object?>
        {
            ["tabs"] = visible is null ? false : await TabRowsAsync(http, db, config.Caller, visible, cancellationToken),
            ["categories"] = visible is null ? false : await CategoryRowsAsync(db, visible, cancellationToken),
            ["user"] = await CompatUserObject.ForCallerAsync(http, cancellationToken),
            ["branch"] = config.Value("branch"),
            ["theme"] = config.Value("theme"),
            ["style"] = config.Value("style"),
            ["version"] = HomePortVersion.Text,
            ["settings"] = LaunchSettings.Build(http, config, secretExpiry),
            ["plugins"] = Plugins(config),
            ["appearance"] = Appearance(config),
            ["status"] = new Dictionary<string, object?>
            {
                // Host paths, user names and the runtime version are left out on purpose (docs/spec/api/misc.md).
                ["status"] = configured ? "ok" : "wizard",
                ["writable"] = "yes",
                ["minVersion"] = "yes",
                ["dependenciesActive"] = Array.Empty<string>(),
                ["dependenciesInactive"] = Array.Empty<string>(),
                ["version"] = HomePortVersion.Text,
                ["os"] = OperatingSystem.IsWindows() ? "win" : "*nix",
            },
            ["sso"] = Sso(http),
            ["warnings"] = null,
        });
    }

    /// <summary>
    /// The tabs the caller may see. Organizr's UI prepends uncategorised tabs when <c>unsortedTabs</c> is <c>top</c>, so
    /// it sends them highest order first; with <c>bottom</c> lowest first.
    /// </summary>
    private static async Task<List<Tab>> VisibleTabsAsync(HomePortDb db, LaunchConfig config, CancellationToken cancellationToken)
    {
        var groupId = config.Caller.GroupId;
        var visible = (await db.Tabs.AsNoTracking().ToListAsync(cancellationToken)).Where(tab => TabVisibility.IsVisible(tab, groupId));
        var ordered = string.Equals(config.Text("unsortedTabs").Trim(), "bottom", StringComparison.OrdinalIgnoreCase)
            ? visible.OrderBy(t => t.Order).ThenBy(t => t.Id)
            : visible.OrderByDescending(t => t.Order).ThenByDescending(t => t.Id);
        return [.. ordered];
    }

    /// <summary>
    /// Tab rows with the URL variables filled in, plus <c>access_url</c>, the address the caller should open: the
    /// <c>url</c>, or <c>url_local</c> when the tab has only that, as the portal menu does. HomePort doesn't switch to
    /// <c>url_local</c> for clients on the local network (Organizr's local URL feature, Later).
    /// </summary>
    private static async Task<List<JsonObject>> TabRowsAsync(HttpContext http, HomePortDb db, CurrentUser caller, List<Tab> tabs, CancellationToken cancellationToken)
    {
        var user = caller.Id is { } id ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) : null;
        var groupName = await db.Groups.AsNoTracking().Where(g => g.Id == caller.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken);
        var variables = TabUrlContext.For(http, user, groupName) with { GroupId = caller.GroupId };
        return [.. tabs.Select(tab =>
        {
            var row = JsonSerializer.SerializeToNode(CompatRows.Tab(tab, variables), OrganizrResponse.JsonOptions)!.AsObject();
            var url = TabUrls.Substitute(tab.Url, variables);
            row["access_url"] = string.IsNullOrWhiteSpace(url) ? TabUrls.Substitute(tab.LocalUrl, variables) : url;
            return row;
        })];
    }

    /// <summary>Every category by order, with <c>count</c>: how many of the caller's visible tabs it holds.</summary>
    private static async Task<List<JsonObject>> CategoryRowsAsync(HomePortDb db, List<Tab> visible, CancellationToken cancellationToken)
    {
        var categories = await db.Categories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        return [.. categories.Select(category =>
        {
            var row = JsonSerializer.SerializeToNode(CompatRows.Category(category), OrganizrResponse.JsonOptions)!.AsObject();
            row["count"] = visible.Count(tab => tab.CategoryId == category.CategoryId);
            return row;
        })];
    }

    /// <summary>Every <c>...-enabled</c> key, plus <c>includes</c>: every <c>...-include</c> key (docs/spec/api/misc.md).</summary>
    private static Dictionary<string, object?> Plugins(LaunchConfig config)
    {
        var plugins = config.Values.Keys
            .Where(key => key.Contains("-enabled", StringComparison.Ordinal))
            .ToDictionary(key => key, key => (object?)config.Value(key), StringComparer.Ordinal);
        plugins["includes"] = config.Values.Keys
            .Where(key => key.Contains("-include", StringComparison.Ordinal))
            .ToDictionary(key => key, config.Value, StringComparer.Ordinal);
        return plugins;
    }

    private static readonly string[] AppearanceKeys =
    [
        "useLogo", "useLogoLogin", "headerColor", "headerTextColor", "sidebarColor", "sidebarTextColor", "accentColor", "accentTextColor",
        "buttonColor", "buttonTextColor", "buttonHoverColor", "buttonTextHoverColor", "loginWallpaper", "customCss", "customThemeCss",
        "customJava", "customThemeJava",
    ];

    private static Dictionary<string, object?> Appearance(LaunchConfig config)
    {
        var appearance = AppearanceKeys.ToDictionary(key => key, key => (object?)config.Value(key), StringComparer.Ordinal);
        appearance["logo"] = config.Text("logo") is { Length: > 0 } logo ? logo : "homeport-logo.svg";
        appearance["loginLogo"] = config.Text("loginLogo") is { Length: > 0 } loginLogo ? loginLogo : "homeport-logo.svg";
        appearance["title"] = config.Text("title") is { Length: > 0 } title ? title : "HomePort";
        appearance["randomMediaImage"] = false;
        return appearance;
    }

    /// <summary>
    /// What the portal page copies into its own localStorage (auth-and-sso.md §7): the caller's own SSO cookies, so apps
    /// served under the portal's origin find them. Each is the cookie as the browser sent it, or false.
    /// </summary>
    private static Dictionary<string, object> Sso(HttpContext http)
    {
        var cookies = http.Request.Cookies;
        object Cookie(string name) => cookies.TryGetValue(name, out var value) ? value : false;
        var sso = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["myPlexAccessToken"] = Cookie("mpt"),
            ["id_token"] = Cookie("Auth"),
            ["jellyfin_credentials"] = Cookie("jellyfin_credentials"),
            ["komga_token"] = Cookie(PortalMenu.KomgaCookie),
        };
        foreach (var (name, value) in cookies.Where(c => c.Key.Contains("user-", StringComparison.Ordinal)))
        {
            sso[name] = value;
        }

        return sso;
    }
}
