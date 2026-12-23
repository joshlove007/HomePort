using System.Reflection;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Components;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// Puts an admin page in the admin menu: <c>@attribute [AdminNav("Tabs", Icon = Icons.Material.Filled.Tab, Group = "Portal", Order = 20)]</c>.
/// Add a page by adding this attribute; never edit AdminLayout's menu by hand.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class AdminNavAttribute(string title) : Attribute
{
    public string Title { get; } = title;

    /// <summary>A MudBlazor icon, for example <c>Icons.Material.Filled.People</c>.</summary>
    public string? Icon { get; set; }

    /// <summary>
    /// An app's dashboard-icons logo name (<c>plex</c>, <c>jellyfin</c>) shown instead of <see cref="Icon"/> for pages
    /// about one app, so Plex and Jellyfin don't share a glyph. <see cref="Icon"/> is still required.
    /// </summary>
    public string? Logo { get; set; }

    /// <summary>
    /// Menu group the link sits in; null puts it at the top level. <see cref="AdminNav.HomepageGroup"/> ("Homepage")
    /// keeps a widget's settings page out of the menu and lists it on the Homepage admin page instead.
    /// </summary>
    public string? Group { get; set; }

    /// <summary>
    /// The menu entry this page sits under (its path, <c>/admin/plugins</c>), for a page an admin opens from another
    /// one rather than every month. A sub-page isn't in the menu: it gets a "Plugins › Chat" breadcrumb, its parent stays
    /// highlighted, and Ctrl K still finds it. Give it its parent's <see cref="Group"/> too.
    /// </summary>
    public string? Parent { get; set; }

    /// <summary>Lower comes first, within its group. A group sorts by its lowest item.</summary>
    public int Order { get; set; } = 100;

    /// <summary>
    /// A widget settings page with its own refresh field (saved with the page's other settings), so the panel the
    /// admin layout adds at the top leaves refresh out: one field per setting, and no Save writing back a stale value.
    /// </summary>
    public bool EditsRefresh { get; set; }

    /// <summary>
    /// A settings page for several widgets that are one thing to an admin (Custom HTML's eight blocks): it shows each
    /// one's switch and who-sees-it itself, so the shell adds no strip, and the Homepage page lists them as one row.
    /// </summary>
    public bool GroupsWidgets { get; set; }
}

/// <summary>
/// A part of an admin page that used to be a page of its own, so Ctrl K still finds it by name:
/// <c>[AdminNavSection("Categories", "/admin/categories")]</c> on the Tabs page. Never in the menu.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class AdminNavSectionAttribute(string title, string href) : Attribute
{
    public string Title { get; } = title;

    /// <summary>Where it opens: a route of the page, or the page with a <c>#fragment</c>.</summary>
    public string Href { get; } = href;

    /// <summary>The page's icon when null.</summary>
    public string? Icon { get; set; }

    /// <summary>Only Admins see this part, even when Co-Admins may open the page.</summary>
    public bool AdminsOnly { get; set; }
}

/// <param name="Parent">The menu entry a sub-page sits under (<see cref="AdminNavAttribute.Parent"/>); null for menu entries.</param>
/// <param name="IsSection">A part of a page (<see cref="AdminNavSectionAttribute"/>), only for Ctrl K.</param>
internal sealed record AdminNavItem(
    string Title, string? Icon, string? Group, int Order, string Href, int MaxLevel, bool EditsRefresh = false, string? Logo = null,
    bool GroupsWidgets = false, string? Parent = null, bool IsSection = false)
{
    /// <summary>The app logo when the page has one (the generic icon for a name dashboard-icons doesn't have).</summary>
    public Tabs.TabIcon? LogoIcon => Logo is null ? null : Tabs.TabIcons.Logo(Logo);

    /// <summary>In the menu itself, rather than under another entry.</summary>
    public bool InMenu => Parent is null;
}

/// <summary>Finds the admin menu entries by looking for <see cref="AdminNavAttribute"/> on routable components.</summary>
internal static class AdminNav
{
    /// <summary>The group of the homepage widgets' settings pages, which the Homepage page lists instead of the menu.</summary>
    public const string HomepageGroup = "Homepage";

    /// <summary>The Homepage page, every widget settings page's parent.</summary>
    public const string HomepagePath = "/admin/homepage";

    public const string AnnouncementsPath = "/admin/announcements";

    /// <summary>
    /// Pages only the full portal uses: the homepage, its widgets and announcements, with their sections. Front door
    /// only (<see cref="Tabs.PortalMode"/>) leaves them out of the menu and Ctrl K; they still open by address.
    /// </summary>
    public static bool IsPortalOnly(AdminNavItem item) =>
        item.Group == HomepageGroup ||
        new[] { item.Href, item.Parent }.Any(href => href is not null && (SamePath(href, HomepagePath) || SamePath(href, AnnouncementsPath)));

    /// <summary><paramref name="items"/> without the <see cref="IsPortalOnly"/> pages when <paramref name="frontDoor"/>.</summary>
    public static IReadOnlyList<AdminNavItem> ForMode(IEnumerable<AdminNavItem> items, bool frontDoor) =>
        [.. items.Where(item => !frontDoor || !IsPortalOnly(item))];

    /// <summary>
    /// The most entries the menu may have, so it fits a laptop screen without scrolling (about 34px a link and 28px a
    /// group heading under the 64px header). A page that isn't opened every month is a section or a sub-page instead.
    /// </summary>
    public const int MaxMenuEntries = 20;

    /// <summary>Every entry in HomePort.Web, found once.</summary>
    public static IReadOnlyList<AdminNavItem> Items { get; } = Discover(typeof(AdminNav).Assembly);

    internal static IReadOnlyList<AdminNavItem> Discover(Assembly assembly)
    {
        var pages = assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type) && !type.IsAbstract)
            .Select(type => (Type: type, Nav: type.GetCustomAttribute<AdminNavAttribute>(), Route: FirstPlainRoute(type)))
            .Where(page => page.Nav is not null && page.Route is not null)
            .ToList();
        List<AdminNavItem> items = [];
        foreach (var (type, nav, route) in pages)
        {
            // Pages say who may open them; the menu hides what the caller can't open anyway.
            var maxLevel = type.GetCustomAttribute<RequireGroupAttribute>()?.MaxLevel ?? Data.GroupLevels.AnySignedIn;
            var parent = nav!.Parent ?? (nav.Group == HomepageGroup ? HomepagePath : null);
            items.Add(new AdminNavItem(nav.Title, nav.Icon, nav.Group, nav.Order, route!, maxLevel, nav.EditsRefresh, nav.Logo, nav.GroupsWidgets, parent));
            items.AddRange(type.GetCustomAttributes<AdminNavSectionAttribute>().Select(section => new AdminNavItem(
                section.Title, section.Icon ?? nav.Icon, nav.Group, nav.Order, section.Href,
                section.AdminsOnly ? Data.GroupLevels.Admin : maxLevel, Parent: route, IsSection: true)));
        }

        return [.. items.OrderBy(item => item.Order).ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The menu: top-level links first, then each group (ordered by its lowest item), as (group or null, items).
    /// Sub-pages (widget settings, plugins, Directory groups) and sections aren't in it.
    /// </summary>
    public static IEnumerable<(string? Group, IReadOnlyList<AdminNavItem> Items)> Arrange(IEnumerable<AdminNavItem> items)
    {
        var grouped = items.Where(item => item.InMenu).GroupBy(item => item.Group).ToList();
        foreach (var top in grouped.Where(g => g.Key is null))
        {
            yield return (null, [.. top]);
        }

        foreach (var group in grouped.Where(g => g.Key is not null).OrderBy(g => g.Min(item => item.Order)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            yield return (group.Key, [.. group]);
        }
    }

    /// <summary>
    /// What Ctrl K lists after the menu: sub-pages and sections, each after the entry it sits under (in menu order),
    /// and only when the caller may open that entry too.
    /// </summary>
    public static IReadOnlyList<AdminNavItem> Deeper(IReadOnlyList<AdminNavItem> items)
    {
        var menu = Arrange(items).SelectMany(group => group.Items).Select(item => item.Href).ToList();
        return
        [
            .. items
                .Where(item => !item.InMenu && menu.Contains(MenuEntryOf(item, items)?.Href ?? string.Empty))
                .OrderBy(item => menu.IndexOf(MenuEntryOf(item, items)!.Href))
                .ThenBy(item => item.IsSection ? 0 : 1)
                .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>The widget settings pages among <paramref name="items"/>, listed on the Homepage admin page.</summary>
    public static IReadOnlyList<AdminNavItem> HomepageSettings(IEnumerable<AdminNavItem> items) => [.. items.Where(IsHomepageSettings)];

    /// <summary>The widget settings page at <paramref name="path"/>, or null.</summary>
    public static AdminNavItem? HomepageSettingsAt(string path) => At(path) is { } item && IsHomepageSettings(item) ? item : null;

    /// <summary>The page (not a section) registered at <paramref name="path"/>, or null.</summary>
    public static AdminNavItem? At(string path) =>
        Items.FirstOrDefault(item => !item.IsSection && SamePath(item.Href, path));

    /// <summary>
    /// The menu entry a page belongs to: the page itself, the entry a sub-page or section sits under, or for a page
    /// with route values (<c>/admin/oidc/keycloak</c>, <c>/admin/users/3/sessions</c>) the entry its path starts with.
    /// Null for paths outside the admin menu.
    /// </summary>
    public static AdminNavItem? MenuEntryFor(string path, IReadOnlyList<AdminNavItem> items)
    {
        path = path.Split('?', '#')[0].TrimEnd('/');
        var item = items.FirstOrDefault(i => !i.IsSection && SamePath(i.Href, path))
            ?? items.FirstOrDefault(i => i.IsSection && SamePath(i.Href.Split('#')[0], path));
        if (item is not null)
        {
            return MenuEntryOf(item, items);
        }

        return items
            .Where(i => i.InMenu && i.Href != "/admin" && path.StartsWith(i.Href.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            .MaxBy(i => i.Href.Length);
    }

    private static AdminNavItem? MenuEntryOf(AdminNavItem item, IReadOnlyList<AdminNavItem> items)
    {
        // A sub-page's parent may itself be a sub-page; follow it up to the menu, at most a few steps.
        for (var depth = 0; depth < 4 && item.Parent is { } parent; depth++)
        {
            if (items.FirstOrDefault(i => !i.IsSection && SamePath(i.Href, parent)) is not { } next)
            {
                return null;
            }

            item = next;
        }

        return item.InMenu ? item : null;
    }

    private static bool IsHomepageSettings(AdminNavItem item) => string.Equals(item.Group, HomepageGroup, StringComparison.Ordinal) && !item.IsSection;

    private static bool SamePath(string a, string b) => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    // A menu can only link to a route without parameters.
    private static string? FirstPlainRoute(Type type) =>
        type.GetCustomAttributes<RouteAttribute>().Select(route => route.Template).FirstOrDefault(template => !template.Contains('{', StringComparison.Ordinal));
}
