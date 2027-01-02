using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Tabs;

namespace HomePort.Web.Components.Portal;

/// <summary>
/// One row of the quick switcher (Ctrl+K): a tab, or an admin page for Co-Admins and up. Exactly one of
/// <see cref="Icon"/> (an app logo) and <see cref="Svg"/> (a Material icon's markup, for admin pages without a logo) is set.
/// </summary>
/// <param name="TabName">Set for tabs shown inside the portal; portal.js then switches panes instead of loading a page.</param>
/// <param name="AdminPage">An admin page, which a live admin page opens without loading the whole app again.</param>
/// <param name="Deeper">An admin sub-page or section (a plugin's settings, Directory groups, Categories): listed only once
/// something is typed, so the empty switcher stays the menu.</param>
public sealed record QuickSwitcherEntry(string Name, string? Detail, string Href, string? TabName, bool NewWindow, TabIcon? Icon, string? Svg, bool AdminPage = false, bool Deeper = false);

internal static class QuickSwitcherEntries
{
    /// <summary>
    /// The caller's tabs in menu order (as the sidebar and launcher list them), then the admin pages their group can open:
    /// the menu's entries, then the pages and sections under them ("Chat · Admin · Plugins").
    /// </summary>
    public static IReadOnlyList<QuickSwitcherEntry> For(PortalMenu menu)
    {
        var categoryOf = menu.Categories
            .SelectMany(category => category.Tabs.Select(tab => (tab, category.Name)))
            .ToDictionary(pair => pair.tab, pair => pair.Name);
        List<QuickSwitcherEntry> entries = [.. menu.LauncherGroups.SelectMany(group => group.Tabs).Select(tab => ForTab(tab, categoryOf.GetValueOrDefault(tab)))];
        if (menu.Caller.Meets(GroupLevels.CoAdmin))
        {
            var visible = AdminPages(menu.Caller, menu.FrontDoor);
            entries.AddRange(AdminNav.Arrange(visible)
                .SelectMany(group => group.Items)
                .Select(item => ForAdminPage(item, item.Group is null ? "Admin" : $"Admin · {item.Group}", deeper: false)));
            entries.AddRange(AdminNav.Deeper(visible)
                .Select(item => ForAdminPage(item, visible.FirstOrDefault(parent => !parent.IsSection && parent.Href == item.Parent) is { } parent ? $"Admin · {parent.Title}" : "Admin", deeper: true)));
        }

        return entries;
    }

    /// <summary>The admin pages and sections <paramref name="caller"/> can open from here.</summary>
    internal static IReadOnlyList<AdminNavItem> AdminPages(CurrentUser caller, bool frontDoor) =>
        [.. AdminNav.ForMode(AdminNav.Items, frontDoor).Where(item => caller.Meets(item.MaxLevel))];

    private static QuickSwitcherEntry ForAdminPage(AdminNavItem item, string detail, bool deeper) =>
        new(item.Title, detail, "/" + item.Href.TrimStart('/'), null, false,
            item.LogoIcon, item.LogoIcon is null ? item.Icon ?? MudBlazor.Icons.Material.Filled.Settings : null, AdminPage: true, Deeper: deeper);

    private static QuickSwitcherEntry ForTab(MenuTab tab, string? category) => tab.Kind switch
    {
        TabKind.NewWindow => new(tab.Name, category, tab.Url!, null, !tab.SameWindow, tab.Icon, null),
        TabKind.AdminSettings => new(tab.Name, category, "/admin", null, false, tab.Icon, null),
        _ => new(tab.Name, category, TabLink.Href(tab.Name), tab.Name, false, tab.Icon, null),
    };
}
