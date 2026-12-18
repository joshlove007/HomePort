using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.QBittorrent;

namespace HomePort.Web.Homepage.Widgets.QBittorrent;

/// <summary>Reads the torrent list with the saved settings and password, for the card, the compat routes and the tests.</summary>
internal static class QBittorrentSource
{
    /// <summary>The name the widget's HTTP clients are registered under.</summary>
    public const string ClientName = "qbittorrent";

    /// <summary>The saved settings and password, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(QBittorrentSettings Settings, string? Password)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<QBittorrentSettings>(QBittorrentSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(QBittorrentSettings.PasswordSecret, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of the saved settings and password (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what
    /// the gate checked is what the card and the compat route load with.
    /// </summary>
    public static Task<(QBittorrentSettings Settings, string? Password)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>
    /// Signs in (or reuses the session <paramref name="sessions"/> keeps) and reads the queue. A URL that isn't a usable
    /// http(s) URL, or qBittorrent being unreachable, throws <see cref="HttpRequestException"/>.
    /// </summary>
    public static Task<QBittorrentSnapshot> LoadAsync(
        IServiceProvider services, QBittorrentSessions sessions, QBittorrentSettings settings, string? password, CancellationToken cancellationToken)
    {
        var server = settings.Server() ?? throw new HttpRequestException("The qBittorrent URL isn't a usable http(s) URL.");
        var client = services.GetRequiredService<IntegrationClients>().Create<QBittorrentClient>(ClientName, server);
        return sessions.LoadQueueAsync(client, settings, password, cancellationToken);
    }

    /// <summary>The queue with the request's snapshot of the saved settings and the shared session.</summary>
    public static async Task<(QBittorrentSettings Settings, QBittorrentSnapshot Queue)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var (settings, password) = await ReadSavedAsync(context);
        var queue = await LoadAsync(context.Services, context.Services.GetRequiredService<QBittorrentSessions>(), settings, password, context.Aborted);
        return (settings, queue);
    }
}
