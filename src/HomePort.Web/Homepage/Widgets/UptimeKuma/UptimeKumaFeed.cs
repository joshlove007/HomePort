using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.UptimeKuma;

namespace HomePort.Web.Homepage.Widgets.UptimeKuma;

/// <summary>What Uptime Kuma's metrics said, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record UptimeKumaReading(UpstreamOutcome Outcome, IReadOnlyList<UptimeKumaMonitor> Monitors);

/// <summary>Reads the monitors with the saved settings and API key, for the card, the compat route and the settings page.</summary>
internal static partial class UptimeKumaFeed
{
    public const string ClientName = "uptimekuma";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>The saved settings and API key, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(UptimeKumaSettings Settings, string? ApiKey)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<UptimeKumaSettings>(UptimeKumaSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(UptimeKumaSettings.ApiKeySecret, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of the saved settings and API key (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what
    /// the gate checked is what the card and the compat route load with.
    /// </summary>
    public static Task<(UptimeKumaSettings Settings, string? ApiKey)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>The monitors for the request's snapshot of the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(UptimeKumaSettings Settings, UptimeKumaReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var (services, cancellationToken) = (context.Services, context.Aborted);
        var (settings, apiKey) = await ReadSavedAsync(context);
        // The gate checked the URL already; a change in between counts as not reachable.
        if (settings.Server() is not { } server)
        {
            return (settings, new UptimeKumaReading(UpstreamOutcome.Unreachable, []));
        }

        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UptimeKumaFeed));
        var reading = await services.GetRequiredService<UpstreamCache<UptimeKumaReading>>().GetAsync(
            Upstream.Key(server, apiKey),
            token => FetchAsync(clients, server, apiKey, token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            cancellationToken);
        return (settings, reading);
    }

    /// <summary>One uncached call. Throws when Uptime Kuma can't be reached or doesn't answer in time.</summary>
    public static async Task<UptimeKumaReading> FetchAsync(IntegrationClients clients, IntegrationServer server, string? apiKey, CancellationToken cancellationToken)
    {
        var answer = await clients.Create<UptimeKumaClient>(ClientName, server).GetMonitorsAsync(apiKey, cancellationToken);
        return answer.Monitors is { } monitors
            ? new UptimeKumaReading(UpstreamOutcome.Ok, monitors)
            : new UptimeKumaReading(Upstream.Failure(answer.Status), []);
    }

    private static UptimeKumaReading Failed(ILogger logger, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new UptimeKumaReading(Upstream.OutcomeOf(exception), []);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Uptime Kuma couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
