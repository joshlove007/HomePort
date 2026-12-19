using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Downloaders;

namespace HomePort.Web.Homepage.Widgets.Downloaders;

/// <summary>Reads a download client's queue with its saved settings and credential, for the card, the compat routes and the tests.</summary>
internal static class DownloaderSource
{
    /// <summary>The saved settings and credential, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(DownloaderSettings Settings, string? Secret)> ReadSavedAsync(IServiceProvider services, DownloaderApp app, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await app.ReadSettings(services.GetRequiredService<SettingsStore>(), cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(app.SecretName, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of the saved settings and credential (<see cref="HomepageWidgetContext.SnapshotAsync"/>):
    /// read inside the gate by <see cref="MissingSettingAsync"/>, so what the gate checked is what the queue loads with.
    /// </summary>
    public static Task<(DownloaderSettings Settings, string? Secret, bool HasSecret)> ReadSavedAsync(HomepageWidgetContext context, DownloaderApp app)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.Services;
        var secrets = services.GetRequiredService<SecretStore>();
        return context.SnapshotAsync(async () =>
        (
            await app.ReadSettings(services.GetRequiredService<SettingsStore>(), context.Aborted),
            await secrets.GetAsync(app.SecretName, context.Aborted),
            await secrets.ExistsAsync(app.SecretName, context.Aborted)
        ));
    }

    /// <summary>The queue with the request's snapshot of the saved settings and the shared sessions.</summary>
    public static async Task<(DownloaderSettings Settings, DownloaderSnapshot Queue)> LoadSavedAsync(HomepageWidgetContext context, DownloaderApp app)
    {
        var (settings, secret, _) = await ReadSavedAsync(context, app);
        var queue = await app.Load(context.Services, context.Services.GetRequiredService<DownloaderSessions>(), settings, secret, context.Aborted);
        return (settings, queue);
    }

    /// <summary>
    /// A typed client for the app at the settings' URL. A URL that isn't a usable http(s) URL throws
    /// <see cref="HttpRequestException"/>, like an app that can't be reached.
    /// </summary>
    public static TClient Client<TClient>(IServiceProvider services, string type, DownloaderSettings settings)
    {
        var server = settings.Server() ?? throw new HttpRequestException("The URL isn't a usable http(s) URL.");
        return services.GetRequiredService<IntegrationClients>().Create<TClient>(type, server);
    }

    /// <summary>Organizr's "not_empty" check, on the request's snapshot: the URL, and the credential when the app can't work without one.</summary>
    public static async Task<string?> MissingSettingAsync(DownloaderApp app, HomepageWidgetContext context)
    {
        var (settings, _, hasSecret) = await ReadSavedAsync(context, app);
        return !settings.HasAddress() ? app.UrlKey
            : app.SecretKey is { } key && !hasSecret ? key
            : null;
    }

    /// <summary>An app that couldn't be reached or answered in time (as opposed to one that answered something odd).</summary>
    public static bool IsTransport(Exception exception) => exception is HttpRequestException or TaskCanceledException or IOException;

    /// <summary>The queue entries the card and the Organizr route list: the settings' filters, then the app's limit (rTorrent).</summary>
    public static IReadOnlyList<DownloadItem> Listed(DownloaderSnapshot queue, DownloaderSettings settings)
    {
        var (hideSeeding, hideCompleted) = settings is TorrentClientSettings torrent ? (torrent.HideSeeding, torrent.HideCompleted) : (false, false);
        var visible = queue.Visible(hideSeeding, hideCompleted);
        return settings.ListLimit() is { } limit && visible.Count > limit ? [.. visible.Take(limit)] : visible;
    }
}
