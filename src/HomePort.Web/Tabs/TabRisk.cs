using HomePort.Data;
using HomePort.Web.Dock;

namespace HomePort.Web.Tabs;

/// <summary>
/// Which tab changes are High risk for the admin API (docs/admin-api.md "Tabs, categories and groups"): showing a tab to
/// people who couldn't see it before, letting the app in an iframe tab do more than before, and bringing back a Dock
/// pairing. Like the gate's "lets more people in", these need <c>admin:high</c> from a token.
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
    /// The app in an iframe tab may do or learn something it couldn't before: a <c>sandbox</c> token or an <c>allow</c>
    /// feature it didn't have, no sandbox at all, or a <c>referrerpolicy</c> that tells it more about where it's shown.
    /// Compares what the portal would render (<see cref="Rendered"/>), its Dock pairing's frame included; a tab that wasn't
    /// shown in a frame before is compared with Recommended, as a new tab is.
    /// </summary>
    public static bool LoosensFrame(Tab before, Tab after, PortalSettings portal, DockApp? dock)
    {
        if (after.Type != TabType.Iframe)
        {
            return false;
        }

        var old = before.Type == TabType.Iframe ? Rendered(before, portal, dock) : FramePolicy.Recommended;
        var now = Rendered(after, portal, dock);
        var sandbox = old.Sandbox is not null &&
            (now.Sandbox is null || PortalSettings.Tokens(now.Sandbox).Except(PortalSettings.Tokens(old.Sandbox)).Any());
        var (cross, same, downgrade) = Discloses(old.ReferrerPolicy);
        var told = Discloses(now.ReferrerPolicy);
        var referrer = told.Cross > cross || told.Same > same || told.Downgrade > downgrade;
        return sandbox || referrer || now.Features.Except(old.Features).Any() || old.DeniedFeatures.Except(now.DeniedFeatures).Any();
    }

    /// <summary>
    /// What a <c>referrerpolicy</c> tells the app about where it's shown, for a cross-origin app, a same-origin one and
    /// one over plain http from an https page: 0 nothing, 1 HomePort's origin, 2 the whole address. Without the attribute
    /// the page's own policy applies, which HomePort sends as <c>strict-origin-when-cross-origin</c>.
    /// </summary>
    private static (int Cross, int Same, int Downgrade) Discloses(string? policy) => policy switch
    {
        "no-referrer" => (0, 0, 0),
        "same-origin" => (0, 2, 0),
        "strict-origin" => (1, 1, 0),
        "origin" => (1, 1, 1),
        _ => (1, 2, 0),
    };

    /// <summary>
    /// The frame the portal gives an iframe tab (<see cref="PortalMenu.FrameFor"/>): its Dock pairing's while that still
    /// applies (<see cref="DockedTab.For"/>), else its preset's.
    /// </summary>
    private static FramePolicy Rendered(Tab tab, PortalSettings portal, DockApp? dock) =>
        Docked(tab, dock) is { } docked ? docked.Frame : FramePolicy.For(tab, portal);

    /// <summary>
    /// A Dock pairing kept while the tab opened something else applies again (the tab opens in the portal again, or its
    /// address is the app's again), bringing back everything it was granted: searching with people's rights, navigation.
    /// </summary>
    public static bool RestoresDock(Tab before, Tab after, DockApp? dock) => Docked(before, dock) is null && Docked(after, dock) is not null;

    /// <summary>Changes what a Dock pairing goes by: how the tab opens, its address or its frame.</summary>
    public static bool TouchesDock(Tab before, Tab after) =>
        before.Type != after.Type || before.Url != after.Url || before.LocalUrl != after.LocalUrl || before.IframeSecurity != after.IframeSecurity ||
        before.IframeSandbox != after.IframeSandbox || before.IframeAllow != after.IframeAllow || before.IframeReferrerPolicy != after.IframeReferrerPolicy;

    private static DockedTab? Docked(Tab tab, DockApp? dock) =>
        dock is not null && DockApps.Applies(tab, dock) && DockManifest.FromSnapshot(dock.Manifest, dock.Origin) is { } manifest
            ? new DockedTab(dock, manifest)
            : null;
}
