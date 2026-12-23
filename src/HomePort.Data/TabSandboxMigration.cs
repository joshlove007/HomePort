using System.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>Preserves the old empty-sandbox meaning for saved Custom tabs before null becomes explicitly unsandboxed.</summary>
internal static class TabSandboxMigration
{
    internal const string Marker = "tabs.custom-sandbox-null-v1";

    public static async Task ApplyAsync(HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        if (await db.Settings.AnyAsync(setting => setting.Name == Marker, cancellationToken))
        {
            return;
        }

        await db.Tabs.Where(tab => tab.IframeSecurity == IframeSecurity.Custom && tab.IframeSandbox == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(tab => tab.IframeSandbox, string.Empty), cancellationToken);
        db.Settings.Add(new SettingsSection { Name = Marker, Json = "{}", Updated = time.GetUtcNow().UtcDateTime });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
