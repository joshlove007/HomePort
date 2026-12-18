using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Integrations.Jellyfin;

/// <summary>
/// Who HomePort is to Jellyfin for one call: the server, the device (one stable id per person and browser, so a new
/// sign-in replaces the last one instead of piling up sessions), an access token or API key, and the browser's address.
/// </summary>
public sealed record JellyfinCaller(Uri BaseUrl, string DeviceId, string? Token = null, string? ClientIp = null)
{
    public JellyfinCaller WithToken(string? token) => this with { Token = token };

    public override string ToString() => $"JellyfinCaller {{ BaseUrl = {BaseUrl}, DeviceId = {DeviceId} }}";
}

/// <summary>Jellyfin's <c>AuthenticationResult</c>. The access token is a credential: never log it.</summary>
public sealed record JellyfinAuthResult(JellyfinUser? User, string? AccessToken, string? ServerId)
{
    public override string ToString() => $"JellyfinAuthResult {{ User = {User?.Name}, ServerId = {ServerId} }}";
}

public sealed record JellyfinUser(string? Id, string? Name, JellyfinUserPolicy? Policy);

public sealed record JellyfinUserPolicy(bool IsAdministrator, bool IsDisabled, bool IsHidden);

/// <summary>A started Quick Connect request. The secret redeems it once approved: never log it.</summary>
public sealed record JellyfinQuickConnect(string? Code, string? Secret)
{
    public override string ToString() => "JellyfinQuickConnect { *** }";
}

public sealed record JellyfinPublicInfo(string? ServerName, string? Version, string? Id);

public sealed record JellyfinSystemInfo(string? ServerName, string? Version, string? Id, bool HasPendingRestart);

public sealed record JellyfinPluginInfo(string? Name, string? Version, string? Id, string? Status);

public sealed record JellyfinSession(JsonElement? NowPlayingItem)
{
    public bool IsPlaying => NowPlayingItem is { ValueKind: JsonValueKind.Object };
}

/// <summary>A plugin repository. Anything else Jellyfin sends is kept, so saving the list back loses nothing.</summary>
public sealed record JellyfinRepository(string? Name, string? Url, bool Enabled)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; init; }
}
