using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>
/// One of an account's identifiers (user name, principal name, primary email) or other email addresses under
/// <see cref="KeyOf"/>, so a sign-in name, a collision check or a password reset request finds its accounts with an index
/// instead of reading every account. Kept in step by <see cref="HomePortDb"/> whenever a tracked <see cref="User"/> is
/// saved; brought in line for existing accounts at startup (<see cref="FillAsync"/>). Imports can repeat a value, so a
/// key may belong to several accounts, and any number may list the same other address (<see cref="OtherEmailKind"/> rows are only
/// for finding whom to email).
/// </summary>
[PrimaryKey(nameof(UserId), nameof(Kind), nameof(Key))]
[Index(nameof(Key))]
public sealed class UserIdentifier
{
    public const string UsernameKind = "username";
    public const string EmailKind = "email";
    public const string PrincipalKind = "principal";
    public const string OtherEmailKind = "other";

    public int UserId { get; set; }

    public User? User { get; set; }

    /// <summary><see cref="UsernameKind"/>, <see cref="EmailKind"/>, <see cref="PrincipalKind"/> or <see cref="OtherEmailKind"/>.</summary>
    [MaxLength(16)]
    public required string Kind { get; set; }

    [MaxLength(320)]
    public required string Key { get; set; }

    /// <summary>
    /// How identifiers compare, for sign-in matching and collision checks alike: trimmed, Unicode NFC, lower-cased with
    /// the invariant culture. SQLite's NOCASE only folds ASCII, so this is done here rather than in the database.
    /// </summary>
    public static string KeyOf(string value)
    {
        var trimmed = value.Trim();
        try
        {
            trimmed = trimmed.Normalize(System.Text.NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Not valid Unicode (a lone surrogate): compare it as it is.
        }

        return trimmed.ToLowerInvariant();
    }

    /// <summary><see cref="KeyOf"/> without the Unicode step: é as one character and as e with an accent differ here.</summary>
    public static string AsWritten(string value) => value.Trim().ToLowerInvariant();

    /// <summary>The (kind, key) pairs <paramref name="user"/> has now; blank values have none.</summary>
    public static HashSet<(string Kind, string Key)> Of(User user)
    {
        var found = new HashSet<(string, string)>();
        void Add(string kind, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                found.Add((kind, KeyOf(value)));
                // Almost always the same key. HomePort before ICU only looks for this one, and going back must keep working.
                found.Add((kind, AsWritten(value)));
            }
        }

        Add(UsernameKind, user.Username);
        Add(EmailKind, user.Email);
        Add(PrincipalKind, user.PrincipalName);
        foreach (var other in user.OtherEmailList())
        {
            Add(OtherEmailKind, other);
        }

        return found;
    }

    /// <summary>
    /// Called by <see cref="HomePortDb"/> before every save: brings the rows of each added or changed account in line with
    /// its identifiers (deleted accounts lose theirs through the foreign key).
    /// </summary>
    internal static async Task SyncAsync(HomePortDb db, bool async, CancellationToken cancellationToken)
    {
        if (db.ChangeTracker.AutoDetectChangesEnabled)
        {
            db.ChangeTracker.DetectChanges();
        }

        var changed = db.ChangeTracker.Entries<User>()
            .Where(entry => entry.State == EntityState.Added || (entry.State == EntityState.Modified && ModifiedKinds(entry).Count > 0))
            .ToList();
        foreach (var entry in changed)
        {
            var user = entry.Entity;
            var added = entry.State == EntityState.Added;
            // Only the kinds this save writes: another context may have changed the others since this one read the account,
            // and the save leaves those columns as they are in the database, so their rows must stay too.
            var kinds = added ? AllKinds : ModifiedKinds(entry);
            var wanted = Of(user).Where(pair => kinds.Contains(pair.Kind)).ToHashSet();
            var query = db.UserIdentifiers.Where(row => row.UserId == user.Id && kinds.Contains(row.Kind));
            var stored = added ? [] : async ? await query.ToListAsync(cancellationToken) : query.ToList();
            foreach (var row in stored.Where(row => !wanted.Contains((row.Kind, row.Key))))
            {
                db.UserIdentifiers.Remove(row);
            }

            var have = stored.Select(row => (row.Kind, row.Key)).ToHashSet();
            foreach (var (kind, key) in wanted.Where(pair => !have.Contains(pair)))
            {
                db.UserIdentifiers.Add(new UserIdentifier { User = user, UserId = user.Id, Kind = kind, Key = key });
            }
        }
    }

    /// <summary>Whether the next save adds an account or changes an identifier of one (so its rows need syncing).</summary>
    internal static bool HasChanges(HomePortDb db)
    {
        if (db.ChangeTracker.AutoDetectChangesEnabled)
        {
            db.ChangeTracker.DetectChanges();
        }

        return db.ChangeTracker.Entries<User>().Any(entry => entry.State == EntityState.Added || (entry.State == EntityState.Modified && ModifiedKinds(entry).Count > 0));
    }

    /// <summary>
    /// Stops tracking the rows after every save, whether it worked or not. They're read afresh for every change: a
    /// long-lived context (a Blazor circuit) holding old ones would otherwise delete rows another context already
    /// replaced when it deletes the account, and rows left from a failed save would be added twice on the next one.
    /// </summary>
    internal static void Forget(HomePortDb db)
    {
        foreach (var entry in db.ChangeTracker.Entries<UserIdentifier>().ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private static readonly List<string> AllKinds = [UsernameKind, EmailKind, PrincipalKind, OtherEmailKind];

    private static List<string> ModifiedKinds(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<User> entry)
    {
        var kinds = new List<string>();
        if (entry.Property(u => u.Username).IsModified)
        {
            kinds.Add(UsernameKind);
        }

        if (entry.Property(u => u.Email).IsModified)
        {
            kinds.Add(EmailKind);
        }

        if (entry.Property(u => u.PrincipalName).IsModified)
        {
            kinds.Add(PrincipalKind);
        }

        if (entry.Property(u => u.OtherEmails).IsModified)
        {
            kinds.Add(OtherEmailKind);
        }

        return kinds;
    }
    /// <summary>
    /// Brings the table in line with every account, and returns how many rows that added: all of them after the migration
    /// that adds it or a restore, and the ones whose key came out differently in an earlier version. Usually none, so it
    /// can run at every start. The accounts themselves never change, also when two turn out to have the same key. One
    /// transaction, holding the write lock, so no account changes in between.
    /// </summary>
    public static async Task<int> FillAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var users = await db.Users.AsNoTracking()
            .Select(u => new User { Id = u.Id, Username = u.Username, Email = u.Email, PrincipalName = u.PrincipalName, OtherEmails = u.OtherEmails })
            .ToListAsync(cancellationToken);
        var wanted = users.SelectMany(user => Of(user).Select(pair => (user.Id, pair.Kind, pair.Key))).ToHashSet();
        var stored = await db.UserIdentifiers.ToListAsync(cancellationToken);
        db.UserIdentifiers.RemoveRange(stored.Where(row => !wanted.Remove((row.UserId, row.Kind, row.Key))));
        var rows = wanted.Select(row => new UserIdentifier { UserId = row.Id, Kind = row.Kind, Key = row.Key }).ToList();
        db.UserIdentifiers.AddRange(rows);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return rows.Count;
    }
}
