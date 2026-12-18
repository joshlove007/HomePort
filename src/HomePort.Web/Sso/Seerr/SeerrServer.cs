using HomePort.Integrations.Seerr;

namespace HomePort.Web.Sso.Seerr;

/// <summary>
/// One Seerr server for one sign-in or test: the client, the caller (with that exchange's CSRF state) and the settings.
/// Seerr's public settings are asked for at most once (docs/spec/auth-and-sso.md §7.3: "cached per request").
/// </summary>
internal sealed class SeerrServer(SeerrClient client, SeerrCaller caller, SeerrSsoSettings settings)
{
    private SeerrPublicSettings? _publicSettings;

    public SeerrClient Client => client;

    public SeerrCaller Caller => caller;

    public SeerrSsoSettings Settings => settings;

    public async Task<SeerrPublicSettings> PublicSettingsAsync(CancellationToken cancellationToken) =>
        _publicSettings ??= await client.GetPublicSettingsAsync(caller, cancellationToken);

    /// <summary><c>local</c> or <c>jellyfin</c>; <c>auto</c> asks Seerr which media server it uses (Jellyfin and Emby mean <c>jellyfin</c>).</summary>
    public async Task<string> AuthTypeAsync(CancellationToken cancellationToken)
    {
        var configured = settings.AuthType?.Trim().ToLowerInvariant();
        if (configured is SeerrSsoSettings.AuthLocal or SeerrSsoSettings.AuthJellyfin)
        {
            return configured;
        }

        return (await PublicSettingsAsync(cancellationToken)).MediaServerType is SeerrClient.JellyfinServer or SeerrClient.EmbyServer
            ? SeerrSsoSettings.AuthJellyfin
            : SeerrSsoSettings.AuthLocal;
    }
}
