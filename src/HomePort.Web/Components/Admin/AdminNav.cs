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

internal sealed record AdminNavItem(string Title, string? Icon, string? Group, int Order, string Href, int MaxLevel, bool EditsRefresh = false, string? Logo = null, bool GroupsWidgets = false)
{
    /// <summary>The app logo when the page has one (the generic icon for a name dashboard-icons doesn't have).</summary>
    public Tabs.TabIcon? LogoIcon => Logo is null ? null : Tabs.TabIcons.Logo(Logo);
}

/// <summary>Finds the admin menu entries by looking for <see cref="AdminNavAttribute"/> on routable components.</summary>
internal static class AdminNav
{
    /// <summary>The group of the homepage widgets' settings pages, which the Homepage page lists instead of the menu.</summary>
    public const string HomepageGroup = "Homepage";

    /// <summary>Every entry in HomePort.Web, found once.</summary>
    public static IReadOnlyList<AdminNavItem> Items { get; } = Discover(typeof(AdminNav).Assembly);

    internal static IReadOnlyList<AdminNavItem> Discover(Assembly assembly) =>
        [.. assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type) && !type.IsAbstract)
            .Select(type => (Type: type, Nav: type.GetCustomAttribute<AdminNavAttribute>(), Route: FirstPlainRoute(type)))
            .Where(page => page.Nav is not null && page.Route is not null)
            .Select(page => new AdminNavItem(
                page.Nav!.Title,
                page.Nav.Icon,
                page.Nav.Group,
                page.Nav.Order,
                page.Route!,
                // Pages say who may open them; the menu hides what the caller can't open anyway.
                page.Type.GetCustomAttribute<RequireGroupAttribute>()?.MaxLevel ?? Data.GroupLevels.AnySignedIn,
                page.Nav.EditsRefresh,
                page.Nav.Logo,
                page.Nav.GroupsWidgets))
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The menu: top-level links first, then each group (ordered by its lowest item), as (group or null, items).
    /// Widget settings pages (<see cref="HomepageGroup"/>) aren't in it; see <see cref="HomepageSettings"/>.
    /// </summary>
    public static IEnumerable<(string? Group, IReadOnlyList<AdminNavItem> Items)> Arrange(IEnumerable<AdminNavItem> items)
    {
        var grouped = items.Where(item => !IsHomepageSettings(item)).GroupBy(item => item.Group).ToList();
        foreach (var top in grouped.Where(g => g.Key is null))
        {
            yield return (null, [.. top]);
        }

        foreach (var group in grouped.Where(g => g.Key is not null).OrderBy(g => g.Min(item => item.Order)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            yield return (group.Key, [.. group]);
        }
    }

    /// <summary>The widget settings pages among <paramref name="items"/>, listed on the Homepage admin page.</summary>
    public static IReadOnlyList<AdminNavItem> HomepageSettings(IEnumerable<AdminNavItem> items) => [.. items.Where(IsHomepageSettings)];

    /// <summary>The widget settings page at <paramref name="path"/> (for its "Portal › Homepage" breadcrumb), or null.</summary>
    public static AdminNavItem? HomepageSettingsAt(string path) =>
        Items.FirstOrDefault(item => IsHomepageSettings(item) && string.Equals(item.Href, path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

    private static bool IsHomepageSettings(AdminNavItem item) => string.Equals(item.Group, HomepageGroup, StringComparison.Ordinal);

    // A menu can only link to a route without parameters.
    private static string? FirstPlainRoute(Type type) =>
        type.GetCustomAttributes<RouteAttribute>().Select(route => route.Template).FirstOrDefault(template => !template.Contains('{', StringComparison.Ordinal));
}
