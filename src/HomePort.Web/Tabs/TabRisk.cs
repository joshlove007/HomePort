using HomePort.Data;

namespace HomePort.Web.Tabs;

/// <summary>
/// Which tab changes are High risk for the admin API (docs/admin-api.md "Tabs, categories and groups"): showing a tab to
/// people who couldn't see it before, and letting the app in an iframe tab do more than before. Like the gate's "lets
/// more people in", these need <c>admin:high</c> from a token.
/// </summary>
internal static class TabRisk
{
    /// <summary>
    /// Someone who couldn't see the tab before sees it now: a wider group range, <see cref="Tab.AddToAdmin"/>, or the tab
    /// turned on. Decided by <see cref="TabVisibility.IsVisible"/> for every group level, so it's the portal's own rule.
    /// </summary>
    public static bool ShowsToMore(Tab before, Tab after)
    {
        for (var level = 0; level <= GroupLevels.Max; level++)
        {
            if (TabVisibility.IsVisible(after, level) && !TabVisibility.IsVisible(before, level))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The app in an iframe tab may do something it couldn't before: a <c>sandbox</c> token or an <c>allow</c> feature it
    /// didn't have, or no sandbox at all. Compares what the portal would render (<see cref="FramePolicy.For"/>); a tab
    /// that wasn't shown in a frame before is compared with Recommended, as a new tab is.
    /// </summary>
    public static bool LoosensFrame(Tab before, Tab after, PortalSettings portal)
    {
        if (after.Type != TabType.Iframe)
        {
            return false;
        }

        var old = before.Type == TabType.Iframe ? FramePolicy.For(before, portal) : FramePolicy.Recommended;
        var now = FramePolicy.For(after, portal);
        var sandbox = old.Sandbox is not null &&
            (now.Sandbox is null || PortalSettings.Tokens(now.Sandbox).Except(PortalSettings.Tokens(old.Sandbox)).Any());
        return sandbox || now.Features.Except(old.Features).Any();
    }
}
