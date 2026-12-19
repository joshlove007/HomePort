using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Invites;

/// <summary>
/// What the Invites settings page saves. Who may make invites, how many and whether they may delete them are an
/// admin's (as in the config API, where the section is Admin-only); a co-admin's save keeps the stored ones.
/// </summary>
internal static class InvitesAdmin
{
    public const string AdminOnly = "Only admins can change who makes invites, how many they may have and who may delete them.";

    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, InvitesSettings submitted, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var stored = await InviteRules.ReadSettingsAsync(store, cancellationToken);
        var next = Effective(submitted, stored, caller);
        if (next.ExpiryDays is < 1 or > InvitesSettings.MaxExpiryDays || next.MaximumInvites < 0)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Invites work for 1 to {InvitesSettings.MaxExpiryDays} days");
        }

        // Only a change is checked, so a stored value a co-admin can't fix never blocks their saves.
        var groups = await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken);
        if (next.ManageGroupId != stored.ManageGroupId && !PluginGroups.IsInviteManagers(next.ManageGroupId, groups))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose an existing group for who can make invites");
        }

        if (next.DefaultGroupId is { } group && (!SelfServiceSettings.IsAllowedGroup(group) || !groups.Contains(group)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Invites can't be for Admins, Co-Admins or Guests");
        }

        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "invite.settings", IsAdmin(caller)
            ? "Invites: enabled, manageGroupId, defaultGroupId, expiryDays, maximumInvites, allowDelete"
            : "Invites: enabled, defaultGroupId, expiryDays");
        await store.SaveAsync(InvitesSettings.Section, next, cancellationToken);
        return null;
    }

    /// <summary><paramref name="submitted"/>, with the stored who-may fields unless the caller is an admin.</summary>
    internal static InvitesSettings Effective(InvitesSettings submitted, InvitesSettings stored, CurrentUser caller)
    {
        var admin = IsAdmin(caller);
        return new InvitesSettings
        {
            Enabled = submitted.Enabled,
            DefaultGroupId = submitted.DefaultGroupId,
            ExpiryDays = submitted.ExpiryDays,
            ManageGroupId = admin ? submitted.ManageGroupId : stored.ManageGroupId,
            MaximumInvites = admin ? submitted.MaximumInvites : stored.MaximumInvites,
            AllowDelete = admin ? submitted.AllowDelete : stored.AllowDelete,
        };
    }

    internal static bool IsAdmin(CurrentUser caller) => caller.GroupId == GroupLevels.Admin;
}
