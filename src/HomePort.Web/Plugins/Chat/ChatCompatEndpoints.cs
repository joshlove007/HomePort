using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Compat;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Chat;

/// <summary>
/// Organizr's Chat routes under <c>/api/v2/plugins/chat</c> (docs/spec/plugins.md, "Chat"). Rows use the
/// <c>chatroom</c> table's column names; <c>ip</c> is never kept, <c>uid</c> is the author's user id and
/// <c>gravatar</c> their picture. Posting tells HomePort's own open chats instead of triggering a Pusher event.
/// </summary>
internal static class ChatCompatEndpoints
{
    public static void MapChatCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/plugins/chat/settings", SettingsAsync).RequireCompatGroup(GroupLevels.CoAdmin);

        var plugin = api.MapGroup("/plugins/chat").RequirePlugin(async http =>
            (await ChatSettings.ReadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted)).Enabled);
        plugin.MapGet("/message", ListAsync);
        plugin.MapPost("/message", PostAsync).RequireCompatFormKey();
    }

    private static async Task<IResult> SettingsAsync(HttpContext http, HomePortDb db, SettingsStore store)
    {
        var settings = await ChatSettings.ReadAsync(store, http.RequestAborted);
        return PluginCompat.Form(
            PluginCompat.GroupSelect("CHAT-Auth-include", "Minimum group to use the chat", settings.GroupId, await PluginCompat.GroupOptionsAsync(db, http.RequestAborted)),
            PluginCompat.Number("CHAT-messageLoadLimit", "Messages to show", settings.MessageLoadLimit));
    }

    /// <summary>The level check of <c>CHAT-Auth-include</c>; the API key counts as Admin.</summary>
    private static async Task<(ChatSettings Settings, Auth.CurrentUser Caller, bool Allowed)> CheckAsync(HttpContext http)
    {
        var settings = await ChatSettings.ReadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        var caller = CompatCaller.From(http);
        return (settings, caller, caller.GroupId != GroupLevels.Guest && caller.Meets(settings.GroupId));
    }

    private static async Task<IResult> ListAsync(HttpContext http, HomePortDb db)
    {
        var (settings, _, allowed) = await CheckAsync(http);
        if (!allowed)
        {
            return OrganizrResponse.NotAuthorized();
        }

        var messages = await ChatRules.RecentAsync(db, settings, http.RequestAborted);
        var authorIds = messages.Where(m => m.UserId is not null).Select(m => m.UserId!.Value).Distinct().ToList();
        var pictures = await db.Users.AsNoTracking().Where(u => authorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Image, http.RequestAborted);
        var gravatar = await Gravatar.IsOnAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        return OrganizrResponse.Success(messages.Select(message => Row(message, message.UserId is { } id ? pictures.GetValueOrDefault(id) : null, gravatar)).ToList());
    }

    private static async Task<IResult> PostAsync(HttpContext http, HomePortDb db)
    {
        var (_, caller, allowed) = await CheckAsync(http);
        if (!allowed)
        {
            return OrganizrResponse.NotAuthorized();
        }

        var body = await CompatBody.ReadAsync(http.Request);
        var (message, error) = await ChatRules.PostAsync(http.RequestServices, caller, body.Text("message"), http.RequestAborted);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        var picture = caller.Id is { } id ? await db.Users.Where(u => u.Id == id).Select(u => u.Image).FirstOrDefaultAsync(http.RequestAborted) : null;
        var gravatar = await Gravatar.IsOnAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        return OrganizrResponse.Success(Row(message!, picture, gravatar), "Message sent");
    }

    private static Dictionary<string, object?> Row(ChatMessage message, string? picture, bool gravatar) => new()
    {
        ["id"] = message.Id,
        ["username"] = message.Username,
        ["gravatar"] = PortalMenu.AvatarUrl(picture, gravatar),
        ["uid"] = message.UserId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["date"] = PluginCompat.Date(message.Time),
        ["ip"] = null,
        ["message"] = message.Text,
    };
}
