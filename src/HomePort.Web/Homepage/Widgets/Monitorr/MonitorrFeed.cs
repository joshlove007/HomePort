using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Monitorr;

namespace HomePort.Web.Homepage.Widgets.Monitorr;

/// <summary>What Monitorr's service loop said, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record MonitorrReading(UpstreamOutcome Outcome, IReadOnlyList<MonitorrService> Services);

/// <summary>Reads the services with the saved settings, for the card, the compat route and the settings page.</summary>
internal static partial class MonitorrFeed
{
    public const string ClientName = "monitorr";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>The saved settings, read in one snapshot (<see cref="SettingsSnapshot"/>).</summary>
    public static Task<MonitorrSettings> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(),
            () => services.GetRequiredService<SettingsStore>().GetAsync<MonitorrSettings>(MonitorrSettings.Section, cancellationToken), cancellationToken);

    /// <summary>The request's snapshot of the saved settings: what the gate checked is what the card and the compat route load with.</summary>
    public static Task<MonitorrSettings> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>The services for the request's snapshot of the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(MonitorrSettings Settings, MonitorrReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var settings = await ReadSavedAsync(context);
        if (settings.Server() is not { } server)
        {
            return (settings, new MonitorrReading(UpstreamOutcome.Unreachable, []));
        }

        var services = context.Services;
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MonitorrFeed));
        var reading = await services.GetRequiredService<UpstreamCache<MonitorrReading>>().GetAsync(
            Upstream.Key(server),
            token => FetchAsync(clients, server, token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (settings, reading);
    }

    /// <summary>One uncached call. Throws when Monitorr can't be reached or doesn't answer in time.</summary>
    public static async Task<MonitorrReading> FetchAsync(IntegrationClients clients, IntegrationServer server, CancellationToken cancellationToken)
    {
        var answer = await clients.Create<MonitorrClient>(ClientName, server).GetServicesAsync(cancellationToken);
        return answer.Services is { } services
            ? new MonitorrReading(UpstreamOutcome.Ok, services)
            : new MonitorrReading(Upstream.Failure(answer.Status), []);
    }

    private static MonitorrReading Failed(ILogger logger, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new MonitorrReading(Upstream.OutcomeOf(exception), []);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Monitorr couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
