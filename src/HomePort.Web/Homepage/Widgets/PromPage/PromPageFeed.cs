using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.PromPage;

namespace HomePort.Web.Homepage.Widgets.PromPage;

/// <summary>What PromPage's API said, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record PromPageReading(UpstreamOutcome Outcome, IReadOnlyList<PromPageService> Services);

/// <summary>Reads the services with the saved settings and token, for the card, the compat route and the settings page.</summary>
internal static partial class PromPageFeed
{
    public const string ClientName = "prompage";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>The saved settings and token, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(PromPageSettings Settings, string? Token)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<PromPageSettings>(PromPageSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(PromPageSettings.TokenSecret, cancellationToken)
        ), cancellationToken);

    /// <summary>The request's snapshot of the saved settings and token: what the gate checked is what the card loads with.</summary>
    public static Task<(PromPageSettings Settings, string? Token)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>The services for the request's snapshot of the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(PromPageSettings Settings, PromPageReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var (settings, token) = await ReadSavedAsync(context);
        if (settings.Server() is not { } server)
        {
            return (settings, new PromPageReading(UpstreamOutcome.Unreachable, []));
        }

        var services = context.Services;
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PromPageFeed));
        var reading = await services.GetRequiredService<UpstreamCache<PromPageReading>>().GetAsync(
            Upstream.Key(server, token),
            fetchToken => FetchAsync(clients, server, token, fetchToken),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (settings, reading);
    }

    /// <summary>One uncached call. Throws when PromPage can't be reached or doesn't answer in time.</summary>
    public static async Task<PromPageReading> FetchAsync(IntegrationClients clients, IntegrationServer server, string? token, CancellationToken cancellationToken)
    {
        var answer = await clients.Create<PromPageClient>(ClientName, server).GetServicesAsync(token, cancellationToken);
        return answer.Services is { } services
            ? new PromPageReading(UpstreamOutcome.Ok, services)
            : new PromPageReading(Upstream.Failure(answer.Status), []);
    }

    private static PromPageReading Failed(ILogger logger, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new PromPageReading(Upstream.OutcomeOf(exception), []);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "PromPage couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
