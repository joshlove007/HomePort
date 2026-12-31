using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// Validation for groups (docs/spec/api/users-groups.md). A group's id is its level. The built-in groups (Admin to
/// User, and Guest) can be renamed but not deleted; custom groups get 5 and up.
/// </summary>
internal static class GroupRules
{
    public const int NameLimit = 50;

    public static bool IsBuiltIn(int groupId) => groupId is >= GroupLevels.Admin and <= GroupLevels.User or GroupLevels.Guest;

    /// <summary>Admin and Guest can never be the group new users get.</summary>
    public static bool CanBeDefault(int groupId) => groupId is not GroupLevels.Admin and not GroupLevels.Guest;

    /// <summary>The next custom level: one more than the highest group other than Guest. Null when the levels are used up.</summary>
    public static async Task<int?> NextIdAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var highest = await db.Groups.Where(g => g.Id != GroupLevels.Guest).MaxAsync(g => (int?)g.Id, cancellationToken) ?? GroupLevels.User;
        var next = Math.Max(highest, GroupLevels.User) + 1;
        // 998 is the "any signed-in user" threshold, so custom groups stop below it.
        return next < GroupLevels.AnySignedIn ? next : null;
    }

    public static async Task<AdminError?> CheckNameAsync(HomePortDb db, string? name, int? groupId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return AdminError.NotSupplied("Group name");
        }

        if (name.Length > NameLimit)
        {
            return AdminError.OverLimit(NameLimit);
        }

        return await db.Groups.AnyAsync(g => g.Name == name && g.Id != groupId, cancellationToken)
            ? new AdminError(StatusCodes.Status409Conflict, $"Group name: {name} is already taken")
            : null;
    }

    public static AdminError? CheckImage(string? image) =>
        string.IsNullOrWhiteSpace(image) ? AdminError.NotSupplied("Group image") : null;

    public static AdminError? CheckDefault(Group group) =>
        CanBeDefault(group.Id) ? null : new AdminError(StatusCodes.Status409Conflict, $"Setting {group.Name} as default group is not allowed");

    /// <summary>Makes <paramref name="group"/> the only default group.</summary>
    public static async Task MakeDefaultAsync(HomePortDb db, Group group, CancellationToken cancellationToken)
    {
        await db.Groups.Where(g => g.Id != group.Id && g.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(g => g.IsDefault, false), cancellationToken);
        group.IsDefault = true;
    }

    /// <summary>
    /// Takes a deleted group out of every app's "Also allow these groups" and out of the import's record: a group's id is
    /// its level, so a later group of that level would otherwise get in, or be taken for the imported one.
    /// </summary>
    public static async Task ForgetAsync(HomePortDb db, TimeProvider time, int groupId, CancellationToken cancellationToken)
    {
        await HomePort.Import.OrganizrImport.ForgetGroupAsync(db, groupId, cancellationToken);
        var apps = (await db.GatedApps.ToListAsync(cancellationToken)).Where(a => a.AllowedGroupIds.Contains(groupId)).ToList();
        if (apps.Count == 0)
        {
            return;
        }

        foreach (var app in apps)
        {
            app.AllowedGroupIds = [.. app.AllowedGroupIds.Where(id => id != groupId)];
        }

        await Gate.Proxy.GateConfig.PublishAsync(new SettingsStore(db, time), cancellationToken);
    }

    public static async Task<AdminError?> CheckDeleteAsync(HomePortDb db, Group group, CancellationToken cancellationToken)
    {
        var conflict = StatusCodes.Status409Conflict;
        var notAllowed = new AdminError(conflict, $"Cannot delete group: {group.Name} as it is not allowed");
        if (group.Id is GroupLevels.Admin or GroupLevels.Guest)
        {
            return notAllowed;
        }

        // Organizr's order: Admin and Guest, then members. HomePort's own extra rules (the other built-in groups and
        // the default group) come last, so a group with members gets Organizr's answer.
        if (await db.Users.AnyAsync(u => u.GroupId == group.Id, cancellationToken))
        {
            return new AdminError(conflict, "Cannot delete group as group still has users assigned to it");
        }

        if (IsBuiltIn(group.Id))
        {
            return notAllowed;
        }

        return group.IsDefault
            ? new AdminError(conflict, "Cannot delete the default group; make another group the default first")
            : null;
    }
}
