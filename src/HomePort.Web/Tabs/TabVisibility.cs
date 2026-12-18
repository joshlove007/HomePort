using HomePort.Data;

namespace HomePort.Web.Tabs;

/// <summary>Who sees which tab, and which tab opens first. Rule: docs/spec/api/tabs.md "Visibility rule".</summary>
internal static class TabVisibility
{
    /// <summary>
    /// Enabled, and the caller's group is inside <c>GroupIdMax..GroupId</c>; admins and co-admins also see enabled
    /// tabs marked <see cref="Tab.AddToAdmin"/>. Guests are group 999.
    /// </summary>
    public static bool IsVisible(Tab tab, int callerGroupId) =>
        tab.Enabled &&
        ((tab.GroupIdMax <= callerGroupId && callerGroupId <= tab.GroupId) ||
         (tab.AddToAdmin && callerGroupId <= GroupLevels.CoAdmin));

    /// <summary>The tabs <paramref name="callerGroupId"/> sees, in menu order.</summary>
    public static List<Tab> Visible(IEnumerable<Tab> tabs, int callerGroupId) =>
        [.. tabs.Where(tab => IsVisible(tab, callerGroupId)).OrderBy(tab => tab.Order).ThenBy(tab => tab.Id)];

    /// <summary>The first tab flagged default, else the first one. <paramref name="tabs"/> must already be in menu order.</summary>
    public static Tab? DefaultTab(IEnumerable<Tab> tabs)
    {
        var list = tabs.ToList();
        return list.FirstOrDefault(tab => tab.IsDefault) ?? list.FirstOrDefault();
    }
}
