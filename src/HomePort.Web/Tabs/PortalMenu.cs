using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Plugins.Speedtest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Web.Tabs;

/// <summary>What a tab does when chosen.</summary>
public enum TabKind
{
    Iframe,
    NewWindow,
    Homepage,
    Bookmarks,

    /// <summary>The SpeedTest plugin's page.</summary>
    Speedtest,

    /// <summary>Organizr's internal settings page; in HomePort a link to the admin area.</summary>
    AdminSettings,

    /// <summary>An internal page HomePort doesn't have.</summary>
    OtherInternal,
}

/// <summary>A visible tab as the portal shows it: decoded name, URL with variables filled in, resolved icon.</summary>
public sealed record MenuTab(Tab Tab, string Name, TabKind Kind, string? Url, TabIcon Icon)
{
    /// <summary>Shown inside the portal (as opposed to a new window or the admin area).</summary>
    public bool OpensInPortal => Kind is TabKind.Iframe or TabKind.Homepage or TabKind.Bookmarks or TabKind.Speedtest or TabKind.OtherInternal;

    /// <summary>A new-window tab set to open in the portal's own window instead (<see cref="Tab.SameWindow"/>).</summary>
    public bool SameWindow => Kind == TabKind.NewWindow && Tab.SameWindow;

    /// <summary>
    /// Whether the app is up, from the gate's last check: only for a tab that asks for it (<see cref="Tab.Ping"/>) and
    /// opens an app the gate checks and would let the caller into (<see cref="PortalMenu.HealthRouteFor"/>). An app in
    /// maintenance is off on every tab. Null shows no dot.
    /// </summary>
    internal Reachability? Health { get; init; }
}

internal sealed record MenuCategory(string Name, TabIcon Icon, IReadOnlyList<MenuTab> Tabs);

/// <summary>A run of tiles in the app launcher: a category's tabs under its name, or the unsorted ones.</summary>
public sealed record LauncherGroup(string? Heading, IReadOnlyList<MenuTab> Tabs);

/// <summary>
/// Everything the portal layout and shell page need for the current request: the caller, their visible tabs grouped
/// for the menu, and the default tab. Built once per request (layout and page share it).
/// </summary>
internal sealed partial class PortalMenu
{
    public const string KomgaCookie = "komga_token";

    private static readonly object CacheKey = new();

    public required CurrentUser Caller { get; init; }

    /// <summary>The name shown in the header; empty for guests.</summary>
    public required string DisplayName { get; init; }

    public string? Avatar { get; init; }

    public required PortalSettings Settings { get; init; }

    /// <summary><see cref="PortalNavigation.Sidebar"/> or <see cref="PortalNavigation.Launcher"/>, for this caller.</summary>
    public string Navigation { get; init; } = PortalNavigation.Sidebar;

    public bool UsesSidebar => Navigation == PortalNavigation.Sidebar;

    /// <summary>
    /// Front door only (<see cref="PortalMode"/>): <see cref="Tabs"/> holds only docked apps and apps behind the gate,
    /// without categories, in the app launcher, and the start page is the front door's own.
    /// </summary>
    public bool FrontDoor => Settings.IsFrontDoor;

    /// <summary>All visible tabs in menu order, then the gated apps shown without one (<see cref="StartPageApps"/>).</summary>
    public required IReadOnlyList<MenuTab> Tabs { get; init; }

    /// <summary>Visible tabs with no (existing) category: shown above or below the categories.</summary>
    public required IReadOnlyList<MenuTab> Unsorted { get; init; }

    /// <summary>Categories in order, only those with visible tabs.</summary>
    public required IReadOnlyList<MenuCategory> Categories { get; init; }

    public IEnumerable<MenuTab> PortalTabs => Tabs.Where(tab => tab.OpensInPortal);

    /// <summary>
    /// The launcher's groups, in sidebar order. Unsorted tabs have no heading above the categories, and are "Other"
    /// below them.
    /// </summary>
    public IReadOnlyList<LauncherGroup> LauncherGroups
    {
        get
        {
            List<LauncherGroup> groups = [.. Categories.Select(c => new LauncherGroup(c.Name, c.Tabs))];
            if (Unsorted.Count > 0)
            {
                groups.Insert(Settings.UnsortedAtBottom ? groups.Count : 0, new LauncherGroup(Settings.UnsortedAtBottom && groups.Count > 0 ? "Other" : null, Unsorted));
            }

            return groups;
        }
    }

    /// <summary>
    /// The caller's iframe tabs with their origins. Each URL is resolved against <paramref name="requestUrl"/> (the
    /// page's own address) first, so protocol-relative URLs like <c>//app.example/</c> count too.
    /// </summary>
    public IEnumerable<(MenuTab Tab, string Origin)> IframeOrigins(string requestUrl)
    {
        Uri.TryCreate(requestUrl, UriKind.Absolute, out var page);
        foreach (var tab in PortalTabs.Where(tab => tab.Kind == TabKind.Iframe))
        {
            var resolved = page is not null && Uri.TryCreate(page, tab.Url, out var relative) ? relative
                : Uri.TryCreate(tab.Url, UriKind.Absolute, out var absolute) ? absolute
                : null;
            if (resolved is not null && (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
            {
                yield return (tab, Hosting.SecurityHeaders.Origin(resolved));
            }
        }
    }

    /// <summary>The <c>sandbox</c>, <c>allow</c> and <c>referrerpolicy</c> of an iframe tab's pane: a docked tab's own (protocol §13.4), the least of those while its app has to pair again, or its preset's.</summary>
    public FramePolicy FrameFor(MenuTab tab) => DockFor(tab)?.Frame ?? (WereDocked.Contains(tab.Tab.Id) ? Dock.DockedTab.Nothing : FramePolicy.For(tab.Tab, Settings));

    /// <summary>The caller turned off searching inside docked apps (Account › Preferences).</summary>
    public bool NoAppSearch { get; init; }

    /// <summary>The docked tabs (Dock/DockApps.cs).</summary>
    public Dock.DockApps Docks { get; init; } = new();

    /// <summary>Tabs whose app has to pair again, or can't be told now (<see cref="Dock.DockApps.WasDocked"/>).</summary>
    public IReadOnlySet<int> WereDocked { get; private init; } = new HashSet<int>();

    /// <summary>Tabs that were docked through the gate (<see cref="Dock.DockApps.WasGated"/>).</summary>
    public IReadOnlySet<int> WereGated { get; private init; } = new HashSet<int>();

    /// <summary>Why the tab isn't shown in its frame now, for a docked app or one that was docked through the gate.</summary>
    public string? PauseFor(MenuTab tab) => WereGated.Contains(tab.Tab.Id) && tab.Kind == TabKind.Iframe
        ? !Caller.Meets(GroupLevels.Admin) ? Dock.DockGate.SetUpAgain : Docks.HasMoved(tab.Tab.Id) ? Dock.DockGate.Moved : Dock.DockGate.PairAgain
        : DockFor(tab)?.Pause;

    private readonly Dictionary<int, Dock.DockedTab?> _docked = [];

    private readonly Dictionary<int, string> _dockPauses = [];

    /// <summary>The tab's Dock side when it's docked and that still applies, else null.</summary>
    public Dock.DockedTab? DockFor(MenuTab tab)
    {
        if (!_docked.TryGetValue(tab.Tab.Id, out var docked))
        {
            docked = Guarded(tab.Tab, NullLogger.Instance, () => Dock.DockedTab.For(tab, Docks));
            if (docked is not null && _dockPauses.TryGetValue(tab.Tab.Id, out var pause))
            {
                docked = docked with { Pause = pause };
            }
            _docked[tab.Tab.Id] = docked;
        }

        return docked;
    }

    /// <summary>The tab opened at start-up: the default-flagged one, else the first, among tabs that open in the portal.</summary>
    public MenuTab? DefaultTab
    {
        get
        {
            var tab = TabVisibility.DefaultTab(PortalTabs.Select(entry => entry.Tab));
            return PortalTabs.FirstOrDefault(entry => entry.Tab == tab);
        }
    }

    /// <summary>A visible tab by name (case-insensitive), or null.</summary>
    public MenuTab? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : Tabs.FirstOrDefault(tab => string.Equals(tab.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>No user, no tabs: for the error page.</summary>
    public static PortalMenu Empty { get; } = new()
    {
        Caller = CurrentUser.Guest,
        DisplayName = string.Empty,
        Settings = new PortalSettings(),
        Tabs = [],
        Unsorted = [],
        Categories = [],
    };

    public static async Task<PortalMenu> GetAsync(HttpContext http)
    {
        if (http.Items[CacheKey] is PortalMenu cached)
        {
            return cached;
        }

        var menu = await LoadAsync(http);
        http.Items[CacheKey] = menu;
        return menu;
    }

    private static async Task<PortalMenu> LoadAsync(HttpContext http)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var settingsStore = http.RequestServices.GetRequiredService<SettingsStore>();
        var cancellationToken = http.RequestAborted;
        var caller = CurrentUser.From(http);

        var user = caller.Id is { } id ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) : null;
        var groupName = await db.Groups.AsNoTracking().Where(g => g.Id == caller.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken);
        var settings = await settingsStore.GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken);
        var navigation = await PortalNavigation.ForAsync(settingsStore, settings, user?.Id, cancellationToken);
        var tabs = await db.Tabs.AsNoTracking().Where(t => t.Enabled).ToListAsync(cancellationToken);
        var categories = await db.Categories.AsNoTracking().ToListAsync(cancellationToken);

        var variables = TabUrlContext.For(http, user, groupName);
        var docks = await Dock.DockApps.LoadAsync(db, settingsStore, cancellationToken);

        var options = http.RequestServices.GetRequiredService<Hosting.HomePortOptions>();
        var leftDocks = docks.Damaged ? await Dock.DockApps.LeftAsync(db, settingsStore, options, cancellationToken) : docks;
        var wereDocked = tabs.Where(leftDocks.WasDocked).Select(tab => tab.Id).ToHashSet();
        var wereGated = tabs.Select(tab => tab.Id).Where(leftDocks.WasGated).ToHashSet();

        var publicUrl = options.PublicUrl;

        var logger = http.RequestServices.GetRequiredService<ILogger<PortalMenu>>();

        // HomePort's own API isn't a page to show or go to.
        var visible = TabVisibility.Visible(tabs, caller.GroupId)
            .Select(tab => Guarded(tab, logger, () => ToMenuTab(tab, variables) is not { } shown ? null
                : shown.Url is not null && Auth.ReturnUrls.OpensOwnApi(http.Request, publicUrl, shown.Url) ? null
                // A tab that opens a docked app in a window of its own (its docked tab is another one) leaves HomePort like any other link.
                : shown.Kind == TabKind.NewWindow ? shown with { Url = docks.Outside(shown.Url) } : shown))
            .OfType<MenuTab>()
            .ToList();

        var docked = visible.Where(tab => tab.Kind == TabKind.Iframe)
            .Select(tab => (tab.Tab.Id, Dock: Guarded(tab.Tab, logger, () => Dock.DockedTab.For(tab, docks))))
            .Where(entry => entry.Dock is not null).Select(entry => new KeyValuePair<int, Dock.DockApp>(entry.Id, entry.Dock!.App));
        var dockPauses = await Dock.DockGate.CurrentManyAsync(http.RequestServices, docked, cancellationToken);

        // While the speed test is off its tab only shows to those who can turn it on (its empty state links them there).
        if (visible.Any(tab => tab.Kind == TabKind.Speedtest) && !caller.Meets(GroupLevels.CoAdmin) &&
            !(await SpeedtestSettings.ReadAsync(settingsStore, cancellationToken)).Enabled)
        {
            visible.RemoveAll(tab => tab.Kind == TabKind.Speedtest);
        }

        Func<IReadOnlyList<MenuTab>> startPageApps = () => [];
        if (http.RequestServices.GetService<Gate.Proxy.GateConfig>() is { } checks &&
            http.RequestServices.GetService<Gate.Proxy.GateHealth>() is { } health && Uri.TryCreate(checks.PortalOrigin, UriKind.Absolute, out var portal))
        {
            // Routes first: HealthRoutes adds the forward-auth apps, but lists an app with a host and a path only by host.
            // Apps that are turned off come last, so another app at the same address speaks for the tab.
            List<Gate.Proxy.GateRoute> routes = [.. checks.Routes, .. checks.HealthRoutes, .. checks.DisabledRoutes];
            visible = [.. visible.Select(tab => tab with { Health = HealthOf(tab) })];
            startPageApps = () => StartPageApps.For(http, caller, visible, checks.HealthRoutes, health, portal);

            // Only for someone the gate would let in there: the tab's own group may be wider than the app's.
            Reachability? HealthOf(MenuTab tab) => Guarded<Reachability?>(tab.Tab, logger, () =>
                tab.Url is not null && Uri.TryCreate(portal, tab.Url, out var url) && HealthRouteFor(url, routes, portal) is { } route &&
                (tab.Tab.Ping || route.Maintenance || route.Disabled) && Gate.Proxy.GateRules.LetsIn(http, route, caller, PathString.FromUriComponent(url))
                    ? TabReachability.ForMenu(route, health)
                    : null);
        }

        if (settings.IsFrontDoor)
        {
            // The front door lists docked apps and the apps behind the gate; every other tab is kept, only not shown.
            var gate = http.RequestServices.GetService<Gate.Proxy.GateConfig>();
            var routes = gate?.Routes ?? [];
            visible.RemoveAll(tab => Guarded(tab.Tab, logger, () => Dock.DockedTab.For(tab, docks)) is null && !wereDocked.Contains(tab.Tab.Id) && !IsGated(tab, routes, gate?.PortalHost));
            navigation = PortalNavigation.Launcher;
        }

        // After the front door's filter, so an app only counts as shown when its tab still is.
        visible.AddRange(startPageApps());

        // Category 0 is "Unsorted"; tabs pointing at a deleted category are shown as unsorted too.
        var sorted = categories.Where(c => c.CategoryId != 0 && !settings.IsFrontDoor).OrderBy(c => c.Order).ThenBy(c => c.Id).ToList();
        var knownIds = sorted.Select(c => c.CategoryId).ToHashSet();
        var menuCategories = sorted
            .Select(c => new MenuCategory(
                c.Name,
                TabIcons.Resolve(c.Image),
                [.. visible.Where(tab => tab.Tab.CategoryId == c.CategoryId)]))
            .Where(c => c.Tabs.Count > 0)
            .ToList();

        var menu = new PortalMenu
        {
            Caller = caller,
            DisplayName = user?.NameToShow ?? caller.Username ?? string.Empty,
            Avatar = await AvatarUrlAsync(settingsStore, user?.Image, cancellationToken),
            Settings = settings,
            Docks = docks,
            WereDocked = wereDocked,
            WereGated = wereGated,
            NoAppSearch = user is not null && (await settingsStore.GetAsync<UserPortalSettings>(PortalNavigation.UserSection(user.Id), cancellationToken)).NoAppSearch,
            Navigation = navigation,
            Tabs = visible,
            Unsorted = [.. visible.Where(tab => !knownIds.Contains(tab.Tab.CategoryId))],
            Categories = menuCategories,
        };
        foreach (var (tabId, pause) in dockPauses)
        {
            menu._dockPauses[tabId] = pause;
        }

        return menu;
    }

    /// <summary>
    /// Whether the tab opens an app behind the gate: the gate made the app for it, or its address opens an enabled gated
    /// app (one added on the Gate page has no tab of its own), by host or, in path mode, by HomePort's host and the prefix.
    /// </summary>
    internal static bool IsGated(MenuTab tab, IReadOnlyCollection<Gate.Proxy.GateRoute> routes, string? portalHost)
    {
        if (routes.Any(route => route.TabId == tab.Tab.Id))
        {
            return true;
        }

        if (!Uri.TryCreate(tab.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var host = Gate.GateSettings.NormalizeHostName(url.HostName());
        return routes.Any(route => route.PathPrefix is null
            ? route.Host == host
            : host == portalHost && new PathString(url.AbsolutePath).StartsWithSegments(route.PathPrefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The gated app whose health check speaks for the tab: only when its address is one the gate serves, with HomePort's
    /// own scheme and port. Another port on the same name is another service, which nothing checks.
    /// </summary>
    internal static Gate.Proxy.GateRoute? HealthRouteFor(Uri url, IReadOnlyCollection<Gate.Proxy.GateRoute> routes, Uri portal)
    {
        if (url.Scheme != portal.Scheme || url.Port != portal.Port)
        {
            return null;
        }

        var host = Gate.GateSettings.NormalizeHostName(url.HostName());
        var path = PathString.FromUriComponent(url);
        return routes.FirstOrDefault(route => route.PathPrefix is null
            ? route.Host == host
            : host == Gate.GateSettings.NormalizeHostName(portal.HostName()) && path.StartsWithSegments(route.PathPrefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// What <paramref name="read"/> finds out about one tab, or nothing when it fails: the rest of the menu doesn't depend
    /// on it.
    /// </summary>
    internal static T? Guarded<T>(Tab tab, ILogger logger, Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogBrokenTab(logger, tab.Id, exception.GetType().Name);
            return default;
        }
    }

    [LoggerMessage(EventId = 1402, Level = LogLevel.Warning, Message = "Tab {TabId} couldn't be read for the menu ({Error}). Check its address at Admin > Tabs.")]
    private static partial void LogBrokenTab(ILogger logger, int tabId, string error);

    /// <summary>Null when the tab can't be shown (no usable URL).</summary>
    private static MenuTab? ToMenuTab(Tab tab, TabUrlContext variables)
    {
        var rawUrl = string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url;
        var kind = KindOf(tab.Type, rawUrl);
        string? url = null;
        if (kind is TabKind.Iframe or TabKind.NewWindow)
        {
            url = TabUrls.Safe(TabUrls.Substitute(rawUrl, variables));
            if (url is null)
            {
                return null;
            }
        }

        // Names are stored as typed (the importer decodes Organizr's escaped ones); Razor escapes them when rendering.
        return new MenuTab(tab, tab.Name, kind, url, TabIcons.Resolve(tab.Image));
    }

    // Internal pages are recognised by their Organizr URL (api/v2/page/homepage, api/v2/page/settings,
    // api/v2/plugins/bookmark/page), older forms included, or by the HomePort pages the importer maps them to
    // (/homepage, /admin, /bookmarks) or HomePort's /plugins/speedtest. Type 3 and unknown types open in a new window.
    internal static TabKind KindOf(TabType type, string? url) => type switch
    {
        TabType.Iframe => TabKind.Iframe,
        TabType.Internal when Contains(url, "homepage") => TabKind.Homepage,
        TabType.Internal when Contains(url, "settings") || IsAdminPath(url) => TabKind.AdminSettings,
        TabType.Internal when Contains(url, "bookmark") => TabKind.Bookmarks,
        TabType.Internal when Contains(url, "speedtest") => TabKind.Speedtest,
        TabType.Internal => TabKind.OtherInternal,
        _ => TabKind.NewWindow,
    };

    private static bool Contains(string? url, string value) => url?.Contains(value, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsAdminPath(string? url) =>
        url?.Trim() is { } path && (path.Equals("/admin", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/admin/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The avatar's URL: an absolute or site-relative URL as stored, or a file in the data folder
    /// (<c>images/avatars/&lt;file&gt;</c> or <c>images/tabs/&lt;file&gt;</c>), keeping a <c>?v=</c> cache buster.
    /// </summary>
    /// <param name="gravatar">Whether Gravatar pictures are used (<see cref="Users.Avatars.Gravatar"/>); without, one is null.</param>
    internal static string? AvatarUrl(string? image, bool gravatar)
    {
        image = Users.Avatars.Gravatar.Visible(image, gravatar)?.Trim();
        // Synced, uploaded and imported avatars, and avatars that pointed at an uploaded tab image.
        foreach (var (stored, route) in new[] { ("images/avatars/", TabIcons.AvatarPath), ("images/tabs/", TabIcons.UploadPath) })
        {
            if (image is not null && image.StartsWith(stored, StringComparison.Ordinal))
            {
                var rest = image[stored.Length..];
                var query = rest.IndexOf('?', StringComparison.Ordinal);
                var file = query < 0 ? rest : rest[..query];
                var version = query < 0 ? string.Empty : rest[query..];
                if (TabIcons.IsUploadFileName(file))
                {
                    return route + file + (version.Length is > 3 and <= 67 && version.StartsWith("?v=", StringComparison.Ordinal) && version[3..].All(char.IsAsciiLetterOrDigit) ? version : string.Empty);
                }
            }
        }

        return image is not null &&
               (image.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                image.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                (image.StartsWith('/') && !image.StartsWith("//", StringComparison.Ordinal)))
            ? image
            : null;
    }

    /// <summary><see cref="AvatarUrl"/> with the switch as it's saved.</summary>
    internal static async Task<string?> AvatarUrlAsync(SettingsStore settings, string? image, CancellationToken cancellationToken) =>
        AvatarUrl(await Users.Avatars.Gravatar.VisibleAsync(settings, image, cancellationToken), gravatar: true);
}
