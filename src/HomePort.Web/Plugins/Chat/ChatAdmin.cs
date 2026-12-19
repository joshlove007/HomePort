using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Chat;

/// <summary>What the Chat settings page saves. Who may chat is an admin's (as in the config API); a co-admin's save keeps it.</summary>
internal static class ChatAdmin
{
    public const string AdminOnly = "Only admins can change who can chat.";

    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, ChatSettings submitted, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var stored = await ChatSettings.ReadAsync(store, cancellationToken);
        var next = Effective(submitted, stored, caller);
        if (next.MessageLoadLimit is < 1 or > ChatSettings.MaxLoadLimit || next.RetentionDays is < 0 or > 3650)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Show 1 to {ChatSettings.MaxLoadLimit} messages and keep them 0 to 3650 days");
        }

        // Only a change is checked, so a stored value a co-admin can't fix never blocks their saves.
        if (next.GroupId != stored.GroupId && !PluginGroups.IsChatGroup(next.GroupId, await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose an existing group");
        }

        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "chat.settings", caller.GroupId == GroupLevels.Admin
            ? "Chat: enabled, groupId, messageLoadLimit, retentionDays"
            : "Chat: enabled, messageLoadLimit, retentionDays");
        await store.SaveAsync(ChatSettings.Section, next, cancellationToken);
        return null;
    }

    /// <summary><paramref name="submitted"/>, with the stored group unless the caller is an admin.</summary>
    internal static ChatSettings Effective(ChatSettings submitted, ChatSettings stored, CurrentUser caller) => new()
    {
        Enabled = submitted.Enabled,
        GroupId = caller.GroupId == GroupLevels.Admin ? submitted.GroupId : stored.GroupId,
        MessageLoadLimit = submitted.MessageLoadLimit,
        RetentionDays = submitted.RetentionDays,
    };
}
