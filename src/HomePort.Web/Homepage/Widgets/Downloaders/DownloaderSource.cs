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
    /// The queue for a data route that passed the gate: the item and the saved settings and credential are read as one
    /// snapshot and the gate is checked again on it (<see cref="HomepageGateSnapshot"/>), so the queue is only ever
    /// loaded with settings the caller passed the gate with. On a failure nothing is loaded and the queue is null.
    /// </summary>
    public static async Task<(DownloaderSettings Settings, DownloaderSnapshot? Queue, HomepageGateFailure? Failure)> LoadGatedAsync(
        HomepageWidgetContext context, DownloaderApp app)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.Services;
        var secrets = services.GetRequiredService<SecretStore>();
        var (saved, failure) = await HomepageGateSnapshot.ReadAsync(context, async () =>
        (
            Settings: await app.ReadSettings(services.GetRequiredService<SettingsStore>(), context.Aborted),
            Secret: await secrets.GetAsync(app.SecretName, context.Aborted),
            HasSecret: await secrets.ExistsAsync(app.SecretName, context.Aborted)
        ), s => MissingSetting(app, s.Settings, s.HasSecret));
        if (failure is not null)
        {
            return (saved.Settings, null, failure);
        }

        var queue = await app.Load(services, services.GetRequiredService<DownloaderSessions>(), saved.Settings, saved.Secret, context.Aborted);
        return (saved.Settings, queue, null);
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

    /// <summary>Organizr's "not_empty" check: the URL, and the credential when the app can't work without one.</summary>
    public static async Task<string?> MissingSettingAsync(DownloaderApp app, HomepageWidgetContext context)
    {
        var settings = await app.ReadSettings(context.Services.GetRequiredService<SettingsStore>(), context.Aborted);
        if (string.IsNullOrWhiteSpace(settings.Url))
        {
            return app.UrlKey;
        }

        return app.SecretKey is { } key && !await context.Services.GetRequiredService<SecretStore>().ExistsAsync(app.SecretName, context.Aborted) ? key : null;
    }

    /// <summary><see cref="MissingSettingAsync"/> on settings already read.</summary>
    private static string? MissingSetting(DownloaderApp app, DownloaderSettings settings, bool hasSecret) =>
        string.IsNullOrWhiteSpace(settings.Url) ? app.UrlKey
        : app.SecretKey is { } key && !hasSecret ? key
        : null;

    /// <summary>An app that couldn't be reached or answered in time (as opposed to one that answered something odd).</summary>
    public static bool IsTransport(Exception exception) => exception is HttpRequestException or TaskCanceledException or IOException;
}
