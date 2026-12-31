using HomePort.Data;
using HomePort.Web.Bookmarks;
using HomePort.Web.Components.Portal;

namespace HomePort.Web.Tabs;

/// <summary>A page of HomePort's own that a tab can show, with the name and icon a new tab for it starts with.</summary>
/// <param name="Kind">What the portal makes of it (<see cref="PortalMenu.KindOf"/>).</param>
/// <param name="Hint">What to know before adding it.</param>
public sealed record HomePortPage(TabKind Kind, string Path, string Name, string Icon, string Hint);

/// <summary>The pages the tab editor offers under "a HomePort page", so nobody has to know their addresses.</summary>
public static class HomePortPages
{
    public static IReadOnlyList<HomePortPage> All { get; } =
    [
        new(TabKind.Homepage, "/homepage", "Homepage", "fontawesome::home", "The page with your widgets."),
        new(TabKind.Bookmarks, BookmarkRules.PagePath, BookmarkRules.TabName, BookmarkRules.TabImage, "HomePort's bookmarks, by category."),
        new(TabKind.Speedtest, SpeedtestPage.Path, "Speed test", "dashboard-icons::librespeed", "While the speed test is off, only admins see this tab."),
        new(TabKind.AdminSettings, "/admin", "Admin", "fontawesome::cog", "Opens HomePort's own settings. Only admins can use them."),
    ];

    /// <summary>The page <paramref name="tab"/> shows, also when it's written the way Organizr does; null for an app or an address that's no page here.</summary>
    public static HomePortPage? Of(Tab tab)
    {
        // An address on the local network left over from an app names no page.
        var url = !string.IsNullOrWhiteSpace(tab.Url) ? tab.Url : tab.LocalUrl?.Contains("://", StringComparison.Ordinal) == true ? null : tab.LocalUrl;
        return tab.Type != TabType.Internal || string.IsNullOrWhiteSpace(url) ? null
            : All.FirstOrDefault(page => page.Kind == PortalMenu.KindOf(tab.Type, url));
    }

    /// <summary>
    /// Points <paramref name="tab"/> at <paramref name="page"/>. A name or icon that's empty, or came from another page here,
    /// becomes the page's; anything the person chose stays. A new tab for the Admin page starts at Admins, not at everyone
    /// who signs in; another page after it starts at Users again.
    /// </summary>
    /// <param name="ownAdmins">What this said last time: whether the tab is at Admins because of the Admin page.</param>
    /// <returns>Whether it's the Admin page that put the tab at Admins, and not the person.</returns>
    public static bool Choose(Tab tab, HomePortPage page, bool ownAdmins = false)
    {
        if (page.Kind != TabKind.AdminSettings)
        {
            Leave(tab, ownAdmins);
            ownAdmins = false;
        }
        else if (tab is { Id: 0, GroupId: GroupLevels.User })
        {
            (tab.GroupId, tab.GroupIdMax) = (GroupLevels.Admin, GroupLevels.Admin);
            ownAdmins = true;
        }

        tab.Url = page.Path;
        if (string.IsNullOrWhiteSpace(tab.Name) || All.Any(other => other.Name == tab.Name))
        {
            tab.Name = page.Name;
        }

        if (string.IsNullOrWhiteSpace(tab.Image) || All.Any(other => other.Icon == tab.Image))
        {
            tab.Image = page.Icon;
        }

        return ownAdmins;
    }

    /// <summary>A new tab that no longer shows the Admin page starts at Users again, not at the Admins that page set.</summary>
    public static void Leave(Tab tab, bool ownAdmins)
    {
        if (ownAdmins && tab.GroupId == GroupLevels.Admin)
        {
            tab.GroupId = GroupLevels.User;
        }
    }
}
