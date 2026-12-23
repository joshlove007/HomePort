using HomePort.Data;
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
