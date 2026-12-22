using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>
/// One of an account's identifiers (user name, principal name, primary or other email) under <see cref="KeyOf"/>, so a
/// sign-in name or a collision check finds its accounts with an index instead of reading every account. Kept in step by
/// <see cref="HomePortDb"/> whenever a tracked <see cref="User"/> is saved; filled for existing accounts at startup
/// (<see cref="FillAsync"/>). Imports can repeat a value, so a key may belong to several accounts.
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

    /// <summary>The (kind, key) pairs <paramref name="user"/> has now; blank values have none.</summary>
    public static HashSet<(string Kind, string Key)> Of(User user)
    {
        var found = new HashSet<(string, string)>();
        void Add(string kind, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                found.Add((kind, KeyOf(value)));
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
            .Where(entry => entry.State == EntityState.Added || (entry.State == EntityState.Modified && IdentifierChanged(entry)))
            .Select(entry => entry.Entity)
            .ToList();
        foreach (var user in changed)
        {
            var wanted = Of(user);
            var query = db.UserIdentifiers.Where(row => row.UserId == user.Id);
            var stored = db.Entry(user).State == EntityState.Added ? []
                : async ? await query.ToListAsync(cancellationToken) : query.ToList();
            foreach (var row in stored.Where(row => !wanted.Contains((row.Kind, row.Key))))
            {
                db.UserIdentifiers.Remove(row);
            }

            foreach (var (kind, key) in wanted.Where(pair => !stored.Any(row => row.Kind == pair.Kind && row.Key == pair.Key)))
            {
                db.UserIdentifiers.Add(new UserIdentifier { User = user, UserId = user.Id, Kind = kind, Key = key });
            }
        }
    }

    private static bool IdentifierChanged(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<User> entry) =>
        entry.Property(u => u.Username).IsModified || entry.Property(u => u.Email).IsModified ||
        entry.Property(u => u.PrincipalName).IsModified || entry.Property(u => u.OtherEmails).IsModified;

    /// <summary>
    /// Fills the table from every account when it's empty but accounts exist: after the migration that adds it, or after
    /// restoring a backup made before it. One transaction, holding the write lock, so no account changes in between.
    /// </summary>
    public static async Task<int> FillAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await db.UserIdentifiers.AnyAsync(cancellationToken) || !await db.Users.AnyAsync(cancellationToken))
        {
            return 0;
        }

        var users = await db.Users.AsNoTracking()
            .Select(u => new User { Id = u.Id, Username = u.Username, Email = u.Email, PrincipalName = u.PrincipalName, OtherEmails = u.OtherEmails })
            .ToListAsync(cancellationToken);
        var rows = users.SelectMany(user => Of(user).Select(pair => new UserIdentifier { UserId = user.Id, Kind = pair.Kind, Key = pair.Key })).ToList();
        db.UserIdentifiers.AddRange(rows);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return rows.Count;
    }
}
