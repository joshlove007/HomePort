using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.MediaServer;
using HomePort.Integrations.Plex;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// Where a media server is and how to reach it. <see cref="BaseUri"/> ends in <c>/</c> and is null when the URL isn't
/// usable; <see cref="BrowserBase"/> is where people open the app, for links (null when HomePort doesn't know one).
/// </summary>
internal sealed record MediaConnection(Uri? BaseUri, bool DisableCertCheck, bool UseCustomCertificate, string? ApiKey, Uri? BrowserBase)
{
    /// <summary>
    /// Which server this is, for caches: its address and a fingerprint of its API key. Keys are made per server, so a
    /// server replaced at the same address (which needs its own key) is another server. Never the key itself.
    /// </summary>
    public string ServerKey =>
        $"{BaseUri?.AbsoluteUri}\n{(string.IsNullOrEmpty(ApiKey) ? string.Empty : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("homeport-media-server\n" + ApiKey)))[..32])}";

    public override string ToString() => $"MediaConnection {{ BaseUri = {BaseUri} }}";
}

/// <summary>What one request reads (<see cref="MediaServerApp.ReadAsync"/>): the widget's settings, the connection and the settings shared with Plex.</summary>
internal sealed record MediaSaved(MediaServerWidgetSettings Settings, MediaConnection Connection, PlexSettings Shared);

/// <summary>
/// What differs between the Jellyfin and the Emby widget: names, Organizr's keys, and where the settings and the
/// connection come from. Everything else (data, routes, artwork, the card) is shared and takes one of these.
/// </summary>
internal abstract class MediaServerApp
{
    /// <summary>The widget's type, also the name its HTTP clients are registered under.</summary>
    public abstract string Type { get; }

    public abstract string Title { get; }

    public abstract MediaServerKind Kind { get; }

    public abstract string SettingsPage { get; }

    /// <summary>Organizr's switches of the two blocks (named when a block is off).</summary>
    public abstract string StreamsKey { get; }

    public abstract string RecentKey { get; }

    /// <summary>Organizr's not_empty keys, named when the URL or the API key is missing.</summary>
    public abstract string UrlKey { get; }

    public abstract string ApiKeyKey { get; }

    /// <summary>Organizr's keys for the tab URL and the link template, named when a value is refused.</summary>
    public abstract string TabUrlKey { get; }

    public abstract string LinkKey { get; }

    /// <summary>The secret the widget's own page manages; null when the connection is set up elsewhere (Jellyfin: single sign-on).</summary>
    public virtual string? ApiKeySecret => null;

    public abstract Task<MediaServerWidgetSettings> ReadSettingsAsync(SettingsStore store, CancellationToken cancellationToken);

    public abstract Task SaveSettingsAsync(SettingsStore store, MediaServerWidgetSettings settings, CancellationToken cancellationToken);

    /// <summary>The address, certificate options and API key, as the requests use them.</summary>
    public abstract Task<MediaConnection> ReadConnectionAsync(IServiceProvider services, CancellationToken cancellationToken);

    /// <summary>
    /// The connection <paramref name="settings"/> describe (without a key), for apps whose own page sets it up; null
    /// when it's set up elsewhere.
    /// </summary>
    public virtual MediaConnection? ConnectionOf(MediaServerWidgetSettings settings) => null;

    /// <summary>How strictly the certificate is checked (<see cref="IntegrationHttp.TlsFor"/> unless the app needs stricter).</summary>
    public virtual IntegrationTls TlsFor(IntegrationServer server, bool customCaAvailable) => IntegrationHttp.TlsFor(server, customCaAvailable);

    /// <summary>
    /// The settings, the connection and the settings shared with Plex from one snapshot, so a save in between can't pair a
    /// new key with an old address, or let a request be allowed by one version of the settings and served by another.
    /// </summary>
    public Task<MediaSaved> ReadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        return SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new MediaSaved(
            await ReadSettingsAsync(store, cancellationToken),
            await ReadConnectionAsync(services, cancellationToken),
            await store.GetAsync<PlexSettings>(PlexSettings.Section, cancellationToken)), cancellationToken);
    }

    /// <summary>
    /// The request's snapshot of <see cref="ReadAsync"/> (<see cref="HomepageWidgetContext.SnapshotAsync"/>): read in the
    /// gate's own snapshot by <see cref="MissingSettingAsync"/>, so a route or an image loads with exactly what the gate
    /// authorized, even when an admin saves meanwhile.
    /// </summary>
    public Task<MediaSaved> SnapshotAsync(HomepageWidgetContext context) => context.SnapshotAsync(() => ReadAsync(context.Services, context.Aborted));

    /// <summary>Organizr's not_empty check, on the request's snapshot: the URL, then the API key.</summary>
    public async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var connection = (await SnapshotAsync(context)).Connection;
        return connection.BaseUri is null ? UrlKey : string.IsNullOrEmpty(connection.ApiKey) ? ApiKeyKey : null;
    }
}
