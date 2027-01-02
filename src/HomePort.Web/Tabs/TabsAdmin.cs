using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using HomePort.Web.Gate.Proxy;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>The tab writes shared by the editor, compat routes and the admin API; validation and callers' limits stay with their entry points.</summary>
internal static class TabsAdmin
{
    public static async Task CreateTabAsync(HomePortDb db, Tab tab, CancellationToken cancellationToken)
    {
        await TabRules.ClearOtherDefaultsAsync(db, tab, cancellationToken);
        db.Tabs.Add(tab);
        await db.SaveChangesAsync(cancellationToken);
    }

    public static async Task<List<string>> UpdateTabAsync(HomePortDb db, Tab existing, Tab edited, CancellationToken cancellationToken)
    {
        await TabRules.ClearOtherDefaultsAsync(db, edited, cancellationToken);
        return TabRules.ApplyEdit(db, existing, edited);
    }

    public static async Task UpdateTabAsync(HomePortDb db, Tab tracked, CancellationToken cancellationToken)
    {
        await TabRules.ClearOtherDefaultsAsync(db, tracked, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    public static Task DeleteTabAsync(HomePortDb db, Tab tab, CancellationToken cancellationToken)
    {
        db.Tabs.Remove(tab);
        return db.SaveChangesAsync(cancellationToken);
    }

    public static UserConfirmation DeleteQuestion(string name) => new("Delete tab", $"Delete {name}? It disappears from everyone's menu. This can't be undone.", "Delete");

    /// <summary>
    /// A page's <b>Delete</b>, inside its transaction: the tab with its app address, frame hint and docking, audited. The page
    /// reloads the gate afterwards. A tab that's gone already is fine.
    /// </summary>
    public static async Task<AdminError?> DeleteForPageAsync(IServiceProvider services, CurrentUser caller, TimeProvider time, int id)
    {
        var db = services.GetRequiredService<HomePortDb>();
        if (await db.Tabs.FindAsync(id) is not { } tab)
        {
            return null;
        }

        // Its app address on the gate goes with it; that's a gate change, so it takes an Admin.
        if ((await AppAddresses.RemoveForDeletedTabAsync(db, caller, time, tab)).Error is { } refused)
        {
            return refused;
        }

        await DeleteTabAsync(db, tab, CancellationToken.None);
        AdminAudit.Add(db, caller, time, "tab.delete", AdminAudit.Describe("Tab", id, tab.Name));
        await db.SaveChangesAsync();
        var settings = services.GetRequiredService<SettingsStore>();
        await TabFrameHints.ForgetAsync(db, settings, id, CancellationToken.None);
        await DockApps.ForgetAsync(db, settings, id, CancellationToken.None);
        return null;
    }

    public static Task ReorderTabAsync(HomePortDb db, IReadOnlyList<int> ids, CancellationToken cancellationToken) =>
        TabRules.ReorderAsync(db, ids, cancellationToken);

    /// <summary>Compat accepts explicit positions, including gaps and duplicate positions; those are not the editor's sequential order.</summary>
    public static async Task ReorderTabAsync(HomePortDb db, IReadOnlyList<(int Id, int Order)> items, CancellationToken cancellationToken)
    {
        foreach (var (id, position) in items)
        {
            await db.Tabs.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Order, position), cancellationToken);
        }
    }
}
