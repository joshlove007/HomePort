using System.Collections.Concurrent;
using HomePort.Data;
using HomePort.Integrations;

namespace HomePort.Web.Homepage.Widgets.AppCards;

/// <summary>One shared reading per app card (<see cref="UpstreamCache{T}"/> keeps one entry, so each card has its own).</summary>
internal sealed class AppCardCache(TimeProvider time) : IDisposable
{
    private readonly ConcurrentDictionary<string, UpstreamCache<AppCardReading>> _caches = new(StringComparer.Ordinal);

    public UpstreamCache<AppCardReading> For(string type) => _caches.GetOrAdd(type, _ => new UpstreamCache<AppCardReading>(time));

    public void Dispose()
    {
        foreach (var cache in _caches.Values)
        {
            cache.Dispose();
        }
    }
}

/// <summary>Reads an app card's app with the saved settings and secret, for the card and the settings page.</summary>
internal static partial class AppCardFeed
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>The saved settings and secret, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(AppCardSettings Settings, string? Secret)> ReadSavedAsync(AppCardApp app, IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<AppCardSettings>(app.Section, cancellationToken),
            app.SecretName is { } name ? await services.GetRequiredService<SecretStore>().GetAsync(name, cancellationToken) : null
        ), cancellationToken);

    /// <summary>The request's snapshot of the saved settings and secret: what the gate checked is what the card loads with.</summary>
    public static Task<(AppCardSettings Settings, string? Secret)> ReadSavedAsync(AppCardApp app, HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(app, context.Services, context.Aborted));

    /// <summary>The reading for the request's snapshot of the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(AppCardSettings Settings, AppCardReading Reading)> LoadSavedAsync(AppCardApp app, HomepageWidgetContext context)
    {
        var (settings, secret) = await ReadSavedAsync(app, context);
        if (app.Server(settings) is not { } server)
        {
            return (settings, AppCardReading.Failed(UpstreamOutcome.Unreachable));
        }

        var services = context.Services;
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AppCardFeed));
        var reading = await services.GetRequiredService<AppCardCache>().For(app.Type).GetAsync(
            // Everything the reading depends on: the address, the secret (as a hash) and what's asked for.
            Upstream.Key(server, secret, settings.Url, settings.Entities, settings.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            fetchToken => app.Fetch(new AppCardFetch(clients, server, settings, secret, fetchToken)),
            exception => Failed(logger, app, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (settings, reading);
    }

    private static AppCardReading Failed(ILogger logger, AppCardApp app, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, app.Title, exception.GetType().Name);
        return AppCardReading.Failed(Upstream.OutcomeOf(exception));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{App} couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string app, string error);
}
