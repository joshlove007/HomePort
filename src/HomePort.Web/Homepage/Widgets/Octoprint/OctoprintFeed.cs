using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.OctoPrint;

namespace HomePort.Web.Homepage.Widgets.Octoprint;

/// <summary>What OctoPrint said, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record OctoprintReading(UpstreamOutcome Outcome, OctoPrintStatus? Status);

/// <summary>Reads the printer with the saved settings and API key, for the card, the compat route and the settings page.</summary>
internal static partial class OctoprintFeed
{
    public const string ClientName = "octoprint";

    /// <summary>Shorter than the 10 second refresh, so each viewer still sees the progress move.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>The saved settings and API key, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(OctoPrintSettings Settings, string? ApiKey)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<OctoPrintSettings>(OctoPrintSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(OctoPrintSettings.ApiKeySecret, cancellationToken)
        ), cancellationToken);

    /// <summary>The request's snapshot (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what the gate checked is what is loaded with.</summary>
    public static Task<(OctoPrintSettings Settings, string? ApiKey)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>The printer for the request's snapshot of the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(OctoPrintSettings Settings, OctoprintReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var (services, cancellationToken) = (context.Services, context.Aborted);
        var (settings, apiKey) = await ReadSavedAsync(context);
        if (settings.Server() is not { } server || string.IsNullOrEmpty(apiKey))
        {
            return (settings, new OctoprintReading(UpstreamOutcome.Unreachable, null));
        }

        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OctoprintFeed));
        var reading = await services.GetRequiredService<UpstreamCache<OctoprintReading>>().GetAsync(
            Upstream.Key(server, apiKey),
            token => FetchAsync(clients, server, apiKey, token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            cancellationToken);
        return (settings, reading);
    }

    /// <summary>One uncached read. A key that can't go in a header counts as refused without a call.</summary>
    public static async Task<OctoprintReading> FetchAsync(IntegrationClients clients, IntegrationServer server, string apiKey, CancellationToken cancellationToken)
    {
        if (!OctoPrintClient.IsUsableKey(apiKey))
        {
            return new OctoprintReading(UpstreamOutcome.Refused, null);
        }

        var status = await clients.Create<OctoPrintClient>(ClientName, server).GetStatusAsync(apiKey, cancellationToken);
        return status.Readable ? new OctoprintReading(UpstreamOutcome.Ok, status) : new OctoprintReading(Upstream.Failure(status.Status), null);
    }

    private static OctoprintReading Failed(ILogger logger, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new OctoprintReading(Upstream.OutcomeOf(exception), null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "OctoPrint couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
