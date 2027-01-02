using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Data;

/// <summary>Tells the address an Admin's account had that it was changed. Called once the change is committed.</summary>
public interface IAdminEmailNotice
{
    /// <summary>False when there was no room to send it.</summary>
    bool Changed(string oldAddress, string username);
}

/// <summary>
/// A new email address of the Local account, or of an account that is an Admin or Co-Admin or was one in the last
/// <see cref="Recent"/>, whatever saved it (the Users page, an API, an import, a sync), gets an audit entry of its own,
/// which the security alerts read, and a message to the old address. <see cref="HomePortDb"/> looks at each save for them.
/// Who was an Admin is read from the group changes in the audit log: once those are cleaned up, only the group the account
/// has now counts. Only another address counts, not other capitals (<see cref="IsOther"/>). Neither the entry nor the message holds the new one.
/// Any other account's new address is in its <c>user.update</c> or <c>user.attributes</c> entry only; the alert that it
/// became an Admin names it (<c>AdminHistory</c>).
/// </summary>
public static partial class AdminEmailChanges
{
    public const string Action = "user.admin-email";

    public static readonly TimeSpan Recent = TimeSpan.FromDays(30);

    /// <summary>In the entry's list when the account has no address any more.</summary>
    public const string Removed = "email removed";

    /// <summary>Whether <paramref name="after"/> is another address, rather than the same one with other capitals.</summary>
    public static bool IsOther(string? before, string? after) => !string.Equals(Clean(before), Clean(after), StringComparison.OrdinalIgnoreCase);

    /// <summary>What a new email address is called in an account's entry: the alert that it became an Admin only names another one.</summary>
    public static string InEntry(string? before, string? after) => IsOther(before, after) ? "email" : "email (same address)";

    /// <summary>Who changes accounts with this context, for the entry; null when it's HomePort itself (a sync).</summary>
    public sealed record Actor(int? Id, string? Username);

    /// <summary>Before the save: adds the entries to it. Returns what to do once it worked, or call <see cref="Found.Forget"/>.</summary>
    internal static Found? Add(HomePortDb db)
    {
        var found = db.ChangeTracker.Entries<User>().Where(IsNewAddress).ToList();
        if (found.Count == 0)
        {
            return null;
        }

        var services = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        var now = (services?.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        // Read only when it matters: a sync can change many ordinary accounts in one save.
        var were = found.TrueForAll(IsAdmins) ? [] : WereAdmins(db, now - Recent);
        var changes = found.Where(entry => IsAdmins(entry) || were.Contains(entry.Entity.Id)).Select(entry => (User: entry.Entity,
            OldAddress: entry.Property(u => u.Email).OriginalValue, OldName: entry.Property(u => u.Username).OriginalValue)).ToList();
        if (changes.Count == 0)
        {
            return null;
        }

        var entries = changes.ConvertAll(change => new AuditEntry
        {
            Time = now,
            UserId = db.AccountsChangedBy?.Id,
            Username = db.AccountsChangedBy?.Username,
            Action = Action,
            Detail = $"User {change.User.Id.ToString(CultureInfo.InvariantCulture)} '{change.User.Username}': {(Clean(change.User.Email).Length == 0 ? Removed : "email")}",
        });
        db.AuditLog.AddRange(entries);
        return new Found(db, entries, changes.ConvertAll(change => (change.OldAddress, change.OldName)), services?.GetService<IAdminEmailNotice>());
    }

    // As the account was before this save.
    private static bool IsAdmins(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<User> entry) =>
        entry.Property(u => u.GroupId).OriginalValue <= GroupLevels.CoAdmin || entry.Entity.IsLocalAccount;

    private static bool IsNewAddress(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<User> entry) =>
        entry.State == EntityState.Modified && entry.Property(u => u.Email) is { IsModified: true } email && IsOther(email.OriginalValue, email.CurrentValue);

    // The accounts that left or joined the Admins or Co-Admins since then, by their group changes ("group 1 to 4").
    private static HashSet<int> WereAdmins(HomePortDb db, DateTime since)
    {
        try
        {
            return [.. db.AuditLog.AsNoTracking().Where(a => a.Action == "user.update" && a.Time >= since && a.Detail != null && a.Detail.Contains("group "))
                .Select(a => a.Detail!).AsEnumerable().Select(AdminIn).OfType<int>()];
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException)
        {
            // A log that can't be read never keeps an account from being saved.
            return [];
        }
    }

    // Only HomePort's own text after the name is read: it holds no quote, so the name ends at the last one.
    private static int? AdminIn(string detail) =>
        Head().Match(detail) is { Success: true } head && GroupChange().Match(detail[(detail.LastIndexOf('\'') + 1)..]) is { Success: true } change &&
        (IsAdminLevel(change.Groups[1].Value) || IsAdminLevel(change.Groups[2].Value)) && int.TryParse(head.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id : null;

    private static bool IsAdminLevel(string digits) => int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var level) && level <= GroupLevels.CoAdmin;

    [GeneratedRegex(@"^User ([0-9]+) '")]
    private static partial Regex Head();

    [GeneratedRegex(@"^: (?:.*, )?group ([0-9]+) to ([0-9]+)(?:,|$)")]
    private static partial Regex GroupChange();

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
                    if (!string.IsNullOrWhiteSpace(was.Address) && !notice.Changed(was.Address.Trim(), was.Username))
                    {
                        db.AddressesNotTold++;
                    }
                }));
            }
        }

        /// <summary>The save failed: another try finds the changes again.</summary>
        public void Forget() => entries.ForEach(entry => db.Entry(entry).State = EntityState.Detached);
    }
}
