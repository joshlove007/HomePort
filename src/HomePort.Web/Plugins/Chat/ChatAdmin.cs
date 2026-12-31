using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Chat;

/// <summary>What the Chat settings page and <c>PATCH /settings/chat</c> save. Who may chat is an admin's (as in the config API); a co-admin's save keeps it.</summary>
internal static class ChatAdmin
{
    public const string AdminOnly = "Only admins can change who can chat.";

    public static async Task<AdminError?> SaveAsync(AdminCall call, ChatSettings submitted, CancellationToken cancellationToken)
    {
        var (db, caller) = (call.Db, call.Caller);
        var store = call.Services.GetRequiredService<SettingsStore>();
        var stored = await ChatSettings.ReadAsync(store, cancellationToken);
        var next = Effective(submitted, stored, caller);
        var wrongLimit = next.MessageLoadLimit is < 1 or > ChatSettings.MaxLoadLimit;
        if (wrongLimit || next.RetentionDays is < 0 or > 3650)
        {
            return ApiBody.FieldError(wrongLimit ? "messageLoadLimit" : "retentionDays", $"Show 1 to {ChatSettings.MaxLoadLimit} messages and keep them 0 to 3650 days");
        }

        // Only a change is checked, so a stored value a co-admin can't fix never blocks their saves.
        if (next.GroupId != stored.GroupId && !PluginGroups.IsChatGroup(next.GroupId, await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken)))
        {
            return ApiBody.FieldError("groupId", "Choose an existing group");
        }

        AdminAudit.Add(call, "chat.settings", caller.GroupId == GroupLevels.Admin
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
