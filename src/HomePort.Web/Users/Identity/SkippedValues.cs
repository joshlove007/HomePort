using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Identity;

/// <summary>A value left out at the last sync, and the other accounts that have it now (none: the next sync takes it).</summary>
internal sealed record SkippedValue(IdentityField Field, string Value, string SourceLabel, IReadOnlyList<string> Holders, DateTime Time);

/// <summary>What a directory or single sign-on provider couldn't give an account (<see cref="SyncSkip"/>), for the user editor.</summary>
internal static class SkippedValues
{
    public static async Task<IReadOnlyList<SkippedValue>> ForAsync(HomePortDb db, int userId, CancellationToken cancellationToken)
    {
        var rows = await db.SyncSkips.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.Value).ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        // A source that no longer manages the field (link removed, mapping changed) has nothing to say about it, nor does a
        // note from before the current link was made (unlinked and linked again, or the ID given to someone else).
        var managed = await UserIdentity.ManagedFieldsAsync(db, userId, cancellationToken);
        var linked = await db.ExternalLogins.AsNoTracking().Where(l => l.UserId == userId).Select(l => new { l.Provider, l.Linked }).ToListAsync(cancellationToken);
        var skipped = new List<SkippedValue>();
        foreach (var row in rows)
        {
            if (!Enum.TryParse<IdentityField>(row.Field, out var field) || !managed.TryGetValue(field, out var by) || by.SourceKey != row.Source ||
                !linked.Any(l => l.Provider == row.Source && l.Linked <= row.Time))
            {
                continue;
            }

            var ids = await AccountLookup.HoldersAsync(db, row.Value, 4, cancellationToken);
            var holders = await db.Users.AsNoTracking()
                .Where(u => ids.Contains(u.Id) && u.Id != userId)
                .OrderBy(u => u.Id)
                .Select(u => u.Username)
                .ToListAsync(cancellationToken);
            skipped.Add(new SkippedValue(field, row.Value, by.SourceLabel, holders, row.Time));
        }

        return skipped;
    }
}
