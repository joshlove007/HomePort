using System.Data;
using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Identity;

/// <summary>An account's identity attributes after a sync, for a sign-in to carry on with fresh values. <see cref="Changed"/>: the sync changed some.</summary>
internal sealed record IdentitySnapshot(string? DisplayName, string? PrincipalName, string? Email, string? OtherEmails, bool Changed = false);

/// <summary>The link a sync is for: it only applies while the account still has exactly this link.</summary>
internal sealed record IdentityLink(string Provider, string Issuer, string Subject);

/// <summary>
/// Writes what a source says about a person (<see cref="IdentityValues"/>) to their account, after a directory or single
/// sign-on sign-in and in the scheduled directory refresh. Only the fields that source manages for the account change
/// (see <see cref="UserIdentity"/>); the short user name never does. A principal name or email another account
/// already has is never taken: the old value stays, and a warning, a <c>user.attributes-collision</c> audit entry and a
/// <see cref="SyncSkip"/> say which. Other email addresses are delivery addresses, so they're never refused. A sync never changes which account
/// a sign-in reaches: it runs after the sign-in found the account, needs the very link that sign-in used, and works in
/// its own database scope and write transaction, so a failure leaves the sign-in alone.
/// </summary>
internal static partial class IdentitySync
{
    // A principal name or email another account has leaves the account's own value as it was.
    private const string KeptOld = "kept the old value";

    /// <summary>Applies <paramref name="values"/> from <paramref name="sourceKey"/>. Null when nothing could be applied (no such link, a failure).</summary>
    public static async Task<IdentitySnapshot?> ApplyAsync(
        IServiceScopeFactory scopes, int userId, string sourceKey, IdentityLink link, IdentityValues values, ILogger logger, CancellationToken cancellationToken, string? connection = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            if (connection is not null && !await Auth.Oidc.OidcConnection.IsStillAsync(db, link.Provider, connection, cancellationToken))
            {
                return null;
            }

            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
            var links = await db.ExternalLogins.AsNoTracking().Where(l => l.UserId == userId).ToListAsync(cancellationToken);
            if (user is null || await Auth.ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken) || !links.Any(l => l.Provider == link.Provider && l.Issuer == link.Issuer && l.Subject == link.Subject))
            {
                return null;
            }

            var sources = await IdentitySources.LoadAsync(new SettingsStore(db, time), cancellationToken);
            var managed = UserIdentity.ManagedFields(links, sources);
            var source = sources.Find(sourceKey);
            if (source is null)
            {
                return Snapshot(user);
            }

            bool Mine(IdentityField field) => managed.TryGetValue(field, out var by) && by.SourceKey == sourceKey;
            var changes = new Changes();

            if (Mine(IdentityField.DisplayName) && values.DisplayName is { } displayName && displayName.Value != user.DisplayName)
            {
                user.DisplayName = displayName.Value;
                changes.Changed.Add("display name");
            }

            if (Mine(IdentityField.Username) && values.Username is { Value: { } shortName } && !UserRules.SameIdentifier(shortName, user.Username))
            {
                LogUsernameDiffers(logger, user.Id, source.Label);
            }

            if (Mine(IdentityField.PrincipalName) && values.PrincipalName is { } principal && !string.Equals(principal.Value, user.PrincipalName, StringComparison.Ordinal))
            {
                if (principal.Value is { } value && await AccountLookup.TakenByAsync(db, value, user.Id, cancellationToken) is { } other)
                {
                    changes.Collision(IdentityField.PrincipalName, value, other, KeptOld);
                }
                else
                {
                    user.PrincipalName = principal.Value;
                    changes.Changed.Add("principal name");
                }
            }

            if (Mine(IdentityField.Email) && values.Email is { } email && !string.Equals(email.Value, user.Email, StringComparison.Ordinal))
            {
                if (email.Value is { } value && await AccountLookup.TakenByAsync(db, value, user.Id, cancellationToken) is { } other)
                {
                    changes.Collision(IdentityField.Email, value, other, KeptOld);
                }
                else
                {
                    changes.Changed.Add(AdminEmailChanges.InEntry(user.Email, email.Value));
                    await UserRules.SetEmailAsync(db, user, email.Value, caller: null, cancellationToken);
                }
            }

            // Other addresses are only delivery addresses, so whoever else has them, they're taken as the source gives them.
            var others = Mine(IdentityField.OtherEmails) && values.OtherEmails is { } addresses ? addresses : user.OtherEmailList();

            // Never the primary address, whichever source set which.
            var joined = Join(others.Where(address => !string.Equals(address, user.Email, StringComparison.OrdinalIgnoreCase)));
            var tooLong = !Fits(joined);
            if (joined != user.OtherEmails && !tooLong)
            {
                // Reset links go to these addresses too: one the source took away must not keep a working link.
                await db.AccountTokens.Where(t => t.UserId == user.Id && t.Purpose == AccountToken.ResetPurpose).ExecuteDeleteAsync(cancellationToken);
                user.OtherEmails = joined;
                changes.Changed.Add("other emails");
            }

            var now = time.GetUtcNow().UtcDateTime;
            if (tooLong)
            {
                // Never cut a list short without saying so: the old one stays.
                LogTooLong(logger, user.Id, source.Label, joined!.Length);
                Audit(db, user, now, "user.attributes-refused",
                    $"{AdminAudit.Describe("User", user.Id, user.Username)}: the other email addresses from {source.Label} are {joined.Length} characters together, over the {User.OtherEmailsLimit} HomePort keeps; kept the old ones");
            }

            if (changes.Changed.Count > 0)
            {
                // No quote after the name, so what reads the entry knows where the name ends (AdminHistory).
                Audit(db, user, now, "user.attributes", $"{AdminAudit.Describe("User", user.Id, user.Username, changes.Changed)} from {source.Label.Replace('\'', '\u2019')}");
            }

            foreach (var (field, _, other, outcome) in changes.Collisions)
            {
                var name = Name(field);
                LogCollision(logger, user.Id, name, source.Label, other, outcome);
                Audit(db, user, now, "user.attributes-collision",
                    $"{AdminAudit.Describe("User", user.Id, user.Username)}: the {name} from {source.Label} already belongs to account {other}; {outcome}");
            }

            // A field this source didn't answer for this time (null) keeps what it last left out.
            var answered = new Dictionary<IdentityField, bool>
            {
                [IdentityField.PrincipalName] = values.PrincipalName is not null,
                [IdentityField.Email] = values.Email is not null,
            };
            await RecordSkipsAsync(db, user.Id, sourceKey, field => !Mine(field) || answered.GetValueOrDefault(field), changes, now, cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Snapshot(user) with { Changed = changes.Changed.Count > 0 };
        }
        catch (DbUpdateException exception)
        {
            LogFailed(logger, exception, userId);
            return null;
        }
    }

    /// <summary>Tells <paramref name="db"/> that its tracked <paramref name="user"/> already has these values in the database.</summary>
    public static void Refresh(HomePortDb db, User user, IdentitySnapshot snapshot)
    {
        var entry = db.Entry(user);
        if (entry.State == EntityState.Detached)
        {
            (user.DisplayName, user.PrincipalName, user.Email, user.OtherEmails) = (snapshot.DisplayName, snapshot.PrincipalName, snapshot.Email, snapshot.OtherEmails);
            return;
        }

        Set(entry, nameof(User.DisplayName), snapshot.DisplayName);
        Set(entry, nameof(User.PrincipalName), snapshot.PrincipalName);
        Set(entry, nameof(User.Email), snapshot.Email);
        Set(entry, nameof(User.OtherEmails), snapshot.OtherEmails);
    }

    private static void Set(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<User> entry, string property, string? value)
    {
        var column = entry.Property(property);
        if (column.IsModified)
        {
            return;
        }

        column.CurrentValue = value;
        column.OriginalValue = value;
        column.IsModified = false;
    }

    /// <summary>
    /// The addresses as <see cref="User.OtherEmails"/> stores them: one per line, without duplicates; null for none. Check
    /// <see cref="Fits"/> before storing it: nothing is ever cut off.
    /// </summary>
    public static string? Join(IEnumerable<string> addresses)
    {
        var text = string.Join('\n', addresses.Distinct(StringComparer.OrdinalIgnoreCase));
        return text.Length == 0 ? null : text;
    }

    /// <summary>Whether a joined list fits <see cref="User.OtherEmails"/>.</summary>
    public static bool Fits(string? joined) => (joined?.Length ?? 0) <= User.OtherEmailsLimit;

    // What the user editor shows as left out (SkippedValues): this source's rows, for the fields this sync settled.
    private static async Task RecordSkipsAsync(
        HomePortDb db, int userId, string sourceKey, Func<IdentityField, bool> settled, Changes changes, DateTime now, CancellationToken cancellationToken)
    {
        var found = changes.Collisions.Select(c => (Field: c.Field.ToString(), c.Value)).ToHashSet();
        var stored = await db.SyncSkips.Where(s => s.UserId == userId && s.Source == sourceKey).ToListAsync(cancellationToken);
        foreach (var row in stored)
        {
            if (found.Remove((row.Field, row.Value)))
            {
                row.Time = now;
            }
            else if (!Enum.TryParse<IdentityField>(row.Field, out var field) || settled(field))
            {
                db.SyncSkips.Remove(row);
            }
        }

        db.SyncSkips.AddRange(found.Select(f => new SyncSkip { UserId = userId, Source = sourceKey, Field = f.Field, Value = f.Value, Time = now }));
    }

    private static string Name(IdentityField field) => field == IdentityField.PrincipalName ? "principal name" : "email";

    private static IdentitySnapshot Snapshot(User user) => new(user.DisplayName, user.PrincipalName, user.Email, user.OtherEmails);

    private static void Audit(HomePortDb db, User user, DateTime now, string action, string detail) =>
        db.AuditLog.Add(new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = action, Detail = detail.Length > 2000 ? detail[..2000] : detail });

    private sealed class Changes
    {
        public List<string> Changed { get; } = [];

        /// <summary>Values another account already has: the field, the value, that account, and what this sync did instead.</summary>
        public List<(IdentityField Field, string Value, int Other, string Outcome)> Collisions { get; } = [];

        public void Collision(IdentityField field, string value, int other, string outcome) => Collisions.Add((field, value, other, outcome));
    }

    [LoggerMessage(EventId = 760, Level = LogLevel.Warning, Message = "User {UserId}: the {Field} from {Source} already belongs to account {OtherUserId}; {Outcome}")]
    private static partial void LogCollision(ILogger logger, int userId, string field, string source, int otherUserId, string outcome);

    [LoggerMessage(EventId = 761, Level = LogLevel.Debug, Message = "User {UserId}: {Source} has a different short user name; HomePort never renames an account")]
    private static partial void LogUsernameDiffers(ILogger logger, int userId, string source);

    [LoggerMessage(EventId = 763, Level = LogLevel.Warning, Message = "User {UserId}: the other email addresses from {Source} are {Length} characters together, more than HomePort keeps; kept the old ones")]
    private static partial void LogTooLong(ILogger logger, int userId, string source, int length);

    [LoggerMessage(EventId = 762, Level = LogLevel.Warning, Message = "Couldn't save the identity attributes of user {UserId}; they stay as they were")]
    private static partial void LogFailed(ILogger logger, Exception exception, int userId);
}
