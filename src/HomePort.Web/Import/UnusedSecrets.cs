using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Import;

/// <summary>
/// Secrets an import (or the config API) kept from Organizr that HomePort never reads (<see cref="SecretsInUse"/>), for
/// the list on the import page: names only, never values, and an Admin can delete them one by one.
/// </summary>
internal static class UnusedSecrets
{
    public const string DeleteAction = "import.secret-delete";

    public static async Task<List<string>> ListAsync(HomePortDb db, CancellationToken cancellationToken = default)
    {
        var prefix = SettingsMap.UnmappedSecretName(string.Empty);
        var names = await db.Secrets.AsNoTracking().Where(s => s.Name.StartsWith(prefix)).Select(s => s.Name).ToListAsync(cancellationToken);
        return [.. names.Where(SecretsInUse.IsKeptButUnused).Order(StringComparer.Ordinal)];
    }

    /// <summary>Deletes one and records it in the audit log; false when it isn't a kept-but-unused secret or is gone already.</summary>
    public static async Task<bool> DeleteAsync(HomePortDb db, CurrentUser caller, TimeProvider time, string name, CancellationToken cancellationToken = default)
    {
        if (!SecretsInUse.IsKeptButUnused(name) || await db.Secrets.FindAsync([name], cancellationToken) is not { } secret)
        {
            return false;
        }

        db.Secrets.Remove(secret);
        AdminAudit.Add(db, caller, time, DeleteAction, $"Unused secret '{name}'");
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
