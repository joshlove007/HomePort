using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Data;

/// <summary>Tells the address an Admin's account had that it was changed. Called once the change is committed.</summary>
public interface IAdminEmailNotice
{
    void Changed(string oldAddress, string username);
}

/// <summary>
/// Every new email address of an Admin, a Co-Admin or the Local account, whatever saved it (the Users page, an API, an
/// import, a sync), gets an audit entry of its own, which the security alerts read, and a message to the old address.
/// <see cref="HomePortDb"/> looks at each save for them, so no route can leave it out. Only another address counts, not
/// other capitals. Neither the entry nor the message holds the new one.
/// </summary>
public static class AdminEmailChanges
{
    public const string Action = "user.admin-email";

    /// <summary>Who changes accounts with this context, for the entry; null when it's HomePort itself (a sync).</summary>
    public sealed record Actor(int? Id, string? Username);

    /// <summary>Before the save: adds the entries to it. Returns what to do once it worked, or call <see cref="Found.Forget"/>.</summary>
    internal static Found? Add(HomePortDb db)
    {
        var changes = db.ChangeTracker.Entries<User>().Where(IsAdminsNewAddress).Select(entry => (User: entry.Entity,
            OldAddress: entry.Property(u => u.Email).OriginalValue, OldName: entry.Property(u => u.Username).OriginalValue)).ToList();
        if (changes.Count == 0)
        {
            return null;
        }

        var services = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        var now = (services?.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var entries = changes.ConvertAll(change => new AuditEntry
        {
            Time = now,
            UserId = db.AccountsChangedBy?.Id,
            Username = db.AccountsChangedBy?.Username,
            Action = Action,
            Detail = $"User {change.User.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)} '{change.User.Username}': email",
        });
        db.AuditLog.AddRange(entries);
        return new Found(db, entries, changes.ConvertAll(change => (change.OldAddress, change.OldName)), services?.GetService<IAdminEmailNotice>());
    }

    // As the account was before this save: who becomes an Admin with it raises an alert already.
    private static bool IsAdminsNewAddress(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<User> entry) =>
        entry.State == EntityState.Modified && entry.Property(u => u.Email) is { IsModified: true } email &&
        (entry.Property(u => u.GroupId).OriginalValue <= GroupLevels.CoAdmin || entry.Entity.IsLocalAccount) &&
        !string.Equals(Clean(email.OriginalValue), Clean(email.CurrentValue), StringComparison.OrdinalIgnoreCase);

    private static string Clean(string? address) => address?.Trim() ?? string.Empty;

    internal sealed class Found(HomePortDb db, List<AuditEntry> entries, List<(string? Address, string Username)> old, IAdminEmailNotice? notice)
    {
        /// <summary>The save worked: the old addresses hear of it when its transaction commits.</summary>
        public void Saved()
        {
            if (notice is not null)
            {
                db.OnCommit(() => old.ForEach(was =>
                {
                    if (!string.IsNullOrWhiteSpace(was.Address))
                    {
                        notice.Changed(was.Address.Trim(), was.Username);
                    }
                }));
            }
        }

        /// <summary>The save failed: another try finds the changes again.</summary>
        public void Forget() => entries.ForEach(entry => db.Entry(entry).State = EntityState.Detached);
    }
}
