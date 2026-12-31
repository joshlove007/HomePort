using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <summary>
/// Whether anyone can open the homepage: only a tab shows it, so without one (or with it off) every widget is switched on
/// for nothing. The admin pages say so, with one click that adds the tab or turns it on.
/// </summary>
/// <param name="FrontDoor">HomePort is set to Front door only, which has no homepage.</param>
/// <param name="Shown">An enabled tab shows it.</param>
/// <param name="TurnedOff">The tab that would show it, had it been on.</param>
/// <param name="Off">
/// An Admin said this install doesn't use the homepage (<see cref="SetupChoices"/>), so nothing asks for it. Never while a
/// tab shows it: adding or turning on such a tab, in any way, is using it.
/// </param>
internal sealed record HomepageTab(bool FrontDoor, bool Shown, Tab? TurnedOff, bool Off = false)
{
    /// <summary>The address of the tab made here (<see cref="PortalMenu.KindOf"/> recognises it).</summary>
    public const string Url = "/homepage";

    private const string Name = "Homepage";

    public static async Task<HomepageTab> FindAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        var frontDoor = await PortalMode.IsFrontDoorAsync(settings, cancellationToken);
        var tabs = (await db.Tabs.AsNoTracking().Where(tab => tab.Type == TabType.Internal).OrderBy(tab => tab.Order).ThenBy(tab => tab.Id).ToListAsync(cancellationToken))
            .Where(IsHomepage)
            .ToList();
        var shown = tabs.Exists(tab => tab.Enabled);
        var off = !frontDoor && !shown && (await SetupChoices.LoadAsync(settings, cancellationToken)).Hides(SetupChoices.Homepage);
        return new HomepageTab(frontDoor, !frontDoor && shown, shown ? null : tabs.FirstOrDefault(), off);
    }

    /// <summary>Whether the homepage is off (<see cref="Off"/>); one settings read for an install that uses it.</summary>
    public static async Task<bool> IsOffAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken) =>
        (await SetupChoices.LoadAsync(settings, cancellationToken)).Hides(SetupChoices.Homepage) && (await FindAsync(db, settings, cancellationToken)).Off;

    /// <summary>
    /// "I don't use the homepage": turns its tabs off and notes the choice. The widgets stay as they are. Returns the tabs
    /// it turned off, for <see cref="UndoTurnOffAsync"/>.
    /// </summary>
    public static async Task<(IReadOnlyList<int> Tabs, AdminError? Error)> TurnOffAsync(HomePortDb db, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!caller.Meets(GroupLevels.Admin))
        {
            return ([], AdminError.NotAuthorized);
        }

        var tabs = (await db.Tabs.Where(tab => tab.Type == TabType.Internal && tab.Enabled).OrderBy(tab => tab.Id).ToListAsync(cancellationToken)).Where(IsHomepage).ToList();
        SetEnabled(db, caller, time, tabs, enabled: false);
        var error = await SetupChoices.SaveAsync(db, caller, time, SetupChoices.Homepage, hidden: true, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ([.. tabs.Select(tab => tab.Id)], error);
    }

    /// <summary>Takes <see cref="TurnOffAsync"/> back: the homepage is as it was, with <paramref name="tabs"/> on again.</summary>
    public static async Task<AdminError?> UndoTurnOffAsync(HomePortDb db, CurrentUser caller, TimeProvider time, IReadOnlyList<int> tabs, CancellationToken cancellationToken)
    {
        if (!caller.Meets(GroupLevels.Admin))
        {
            return AdminError.NotAuthorized;
        }

        var back = (await db.Tabs.Where(tab => tabs.Contains(tab.Id) && !tab.Enabled).ToListAsync(cancellationToken)).Where(IsHomepage).ToList();
        SetEnabled(db, caller, time, back, enabled: true);
        var error = await SetupChoices.SaveAsync(db, caller, time, SetupChoices.Homepage, hidden: false, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return error;
    }

    private static void SetEnabled(HomePortDb db, CurrentUser caller, TimeProvider time, IEnumerable<Tab> tabs, bool enabled)
    {
        foreach (var tab in tabs)
        {
            tab.Enabled = enabled;
            AdminAudit.Add(db, caller, time, "tab.update", AdminAudit.Describe("Tab", tab.Id, tab.Name, [nameof(Tab.Enabled)]));
        }
    }

    private static bool IsHomepage(Tab tab) =>
        PortalMenu.KindOf(tab.Type, string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url) == TabKind.Homepage;

    /// <summary>
    /// Turns the homepage's tab on, or adds one as the first in the menu, for the group new tabs get. Does nothing when
    /// a tab shows the homepage by now (a second click, or somebody else).
    /// </summary>
    public static async Task<AdminError?> ShowAsync(HomePortDb db, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken)
    {
        var found = await FindAsync(db, new SettingsStore(db, time), cancellationToken);
        if (found.FrontDoor)
        {
            return new AdminError(StatusCodes.Status409Conflict, "HomePort is set to Front door only, which has no homepage. Change that under Portal settings first.");
        }

        if (await SetupChoices.SaveAsync(db, caller, time, SetupChoices.Homepage, hidden: false, cancellationToken) is { } unsaved)
        {
            return unsaved;
        }

        if (found.Shown)
        {
            return null;
        }

        if (found.TurnedOff is { } off)
        {
            var existing = await db.Tabs.SingleAsync(tab => tab.Id == off.Id, cancellationToken);
            existing.Enabled = true;
            AdminAudit.Add(db, caller, time, "tab.update", AdminAudit.Describe("Tab", existing.Id, existing.Name, [nameof(Tab.Enabled)]));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }

        var added = await TabRules.NewForEditorAsync(db, cancellationToken);
        added.Type = TabType.Internal;
        added.Url = Url;
        added.Image = "materialize::home";
        added.Name = Name;
        // An app's tab may be called Homepage already.
        for (var number = 2; await TabRules.CheckNameAsync(db, added.Name, 0, cancellationToken) is not null; number++)
        {
            added.Name = $"{Name} {number}";
        }

        if (await TabRules.ValidateAsync(db, added, cancellationToken) is { } error)
        {
            return error;
        }

        var others = await db.Tabs.OrderBy(tab => tab.Order).ThenBy(tab => tab.Id).Select(tab => tab.Id).ToListAsync(cancellationToken);
        await TabsAdmin.CreateTabAsync(db, added, cancellationToken);
        await TabsAdmin.ReorderTabAsync(db, [added.Id, .. others], cancellationToken);
        AdminAudit.Add(db, caller, time, "tab.create", AdminAudit.Describe("Tab", added.Id, added.Name));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }
}
