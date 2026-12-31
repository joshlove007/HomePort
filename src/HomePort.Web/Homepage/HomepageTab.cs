using HomePort.Data;
using HomePort.Web.Admin;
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
internal sealed record HomepageTab(bool FrontDoor, bool Shown, Tab? TurnedOff)
{
    /// <summary>The address of the tab made here (<see cref="PortalMenu.KindOf"/> recognises it).</summary>
    public const string Url = "/homepage";

    private const string Name = "Homepage";

    public static async Task<HomepageTab> FindAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        var frontDoor = await PortalMode.IsFrontDoorAsync(settings, cancellationToken);
        var tabs = (await db.Tabs.AsNoTracking().Where(tab => tab.Type == TabType.Internal).OrderBy(tab => tab.Order).ThenBy(tab => tab.Id).ToListAsync(cancellationToken))
            .Where(tab => PortalMenu.KindOf(tab.Type, string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url) == TabKind.Homepage)
            .ToList();
        var shown = tabs.Exists(tab => tab.Enabled);
        return new HomepageTab(frontDoor, !frontDoor && shown, shown ? null : tabs.FirstOrDefault());
    }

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
