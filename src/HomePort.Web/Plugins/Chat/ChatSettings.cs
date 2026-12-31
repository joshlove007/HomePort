using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Plugins.Chat;

/// <summary>
/// The Chat plugin's settings section <c>chat</c> (docs/import.md). Organizr's Pusher keys, sounds and refresh timeout
/// stay in the unmapped bag: HomePort delivers messages itself (server-sent events), with no outside service.
/// </summary>
internal sealed class ChatSettings
{
    public const string Section = "chat";

    public const int MaxLoadLimit = 500;

    /// <summary><c>CHAT-enabled</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>CHAT-Auth-include</c>: the least privileged group that may read and write (signed in only).</summary>
    public int GroupId { get; set; } = GroupLevels.CoAdmin;

    /// <summary><c>CHAT-messageLoadLimit</c>: how many of the newest messages people see.</summary>
    public int MessageLoadLimit { get; set; } = 200;

    /// <summary>HomePort's own: messages older than this many days are deleted; 0 keeps them (as Organizr does).</summary>
    public int RetentionDays { get; set; }

    /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    [JsonIgnore]
    public int LoadLimit => Math.Clamp(MessageLoadLimit, 1, MaxLoadLimit);

    public static async Task<ChatSettings> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<ChatSettings>(Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new ChatSettings();
        }
    }
}

public enum ChatAccessResult
{
    Allowed,
    Disabled,
    SignInRequired,
    Forbidden,
}

/// <summary>Who may use the chat: the plugin is on and the caller is signed in and within <see cref="ChatSettings.GroupId"/>.</summary>
internal static class ChatAccess
{
    /// <summary>The header chat.js sends with every request, so another site can't post with a visitor's cookie (no CORS preflight passes).</summary>
    public const string ClientHeader = "X-HomePort-Chat";

    public static async Task<ChatAccessResult> CheckAsync(HttpContext http) =>
        Check(await ChatSettings.ReadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted), CurrentUser.From(http));

    public static ChatAccessResult Check(ChatSettings settings, CurrentUser caller) =>
        !settings.Enabled ? ChatAccessResult.Disabled
        : !caller.IsSignedIn ? ChatAccessResult.SignInRequired
        : !caller.Meets(settings.GroupId) ? ChatAccessResult.Forbidden
        : ChatAccessResult.Allowed;

    /// <summary>404 while the plugin is off, 401 for guests, 403 for groups above the threshold.</summary>
    public static TBuilder RequireChatAccess<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) => await CheckAsync(context.HttpContext) switch
        {
            ChatAccessResult.Allowed => await next(context),
            ChatAccessResult.Disabled => Results.NotFound(),
            ChatAccessResult.SignInRequired => Results.Unauthorized(),
            _ => Results.StatusCode(StatusCodes.Status403Forbidden),
        });

    /// <summary>400 unless the request carries <see cref="ClientHeader"/>: 1.</summary>
    public static TBuilder RequireChatClient<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter((context, next) =>
            context.HttpContext.Request.Headers[ClientHeader] == "1"
                ? next(context)
                : ValueTask.FromResult<object?>(Results.BadRequest()));
}
