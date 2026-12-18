using System.Net;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Netdata;

namespace HomePort.Web.Homepage.Widgets.Netdata;

/// <summary>An enabled chart slot: its number (1 to 7), settings and the metric its data names (null when it names none).</summary>
internal sealed record NetdataSlot(int Number, NetdataChartSettings Settings, NetdataMetric? Metric);

/// <summary>
/// One reading of every slot's metric, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>).
/// <see cref="Series"/> is in slot order, each newest first with null for a point without data, and null where the slot
/// has no metric or its query failed.
/// </summary>
internal sealed record NetdataReading(UpstreamOutcome Outcome, IReadOnlyList<IReadOnlyList<double?>?> Series);

/// <summary>Reads the enabled charts with the saved settings, for the card, the compat route and the settings page.</summary>
internal static partial class NetdataFeed
{
    public const string ClientName = "netdata";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The request's snapshot of the settings and slots (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what the gate
    /// checked is what the card and the compat route query.
    /// </summary>
    public static Task<(NetdataSettings Settings, IReadOnlyList<NetdataChartSettings> Charts)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));
    /// <summary>The settings and every slot section, read as one snapshot (<see cref="SettingsSnapshot"/>).</summary>
    public static Task<(NetdataSettings Settings, IReadOnlyList<NetdataChartSettings> Charts)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        return SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        {
            var settings = await store.GetAsync<NetdataSettings>(NetdataSettings.Section, cancellationToken);
            var charts = new List<NetdataChartSettings>();
            for (var slot = 1; slot <= NetdataChartSettings.Slots; slot++)
            {
                charts.Add(await store.GetAsync<NetdataChartSettings>(NetdataChartSettings.SectionFor(slot), cancellationToken));
            }

            return (settings, (IReadOnlyList<NetdataChartSettings>)charts);
        }, cancellationToken);
    }

    /// <summary>The enabled slots, in order, each with the metric its data names.</summary>
    public static IReadOnlyList<NetdataSlot> Slots(NetdataSettings settings, IReadOnlyList<NetdataChartSettings> charts) =>
        [.. charts.Select((chart, i) => new NetdataSlot(i + 1, chart, NetdataMetrics.Find(chart.Data, settings.Custom))).Where(slot => slot.Settings.Enabled)];

    /// <summary>The saved settings, their enabled slots and a reading for them, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(IReadOnlyList<NetdataSlot> Slots, NetdataReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var (services, cancellationToken) = (context.Services, context.Aborted);
        var (settings, charts) = await ReadSavedAsync(context);
        var slots = Slots(settings, charts);
        // The gate checked the URL already; a change in between counts as not reachable.
        if (settings.Server() is not { } server)
        {
            return (slots, new NetdataReading(UpstreamOutcome.Unreachable, [.. slots.Select(_ => (IReadOnlyList<double?>?)null)]));
        }

        var metrics = slots.Select(slot => slot.Metric).ToList();
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(NetdataFeed));
        var reading = await services.GetRequiredService<UpstreamCache<NetdataReading>>().GetAsync(
            Upstream.Key(server, null, [.. metrics.Select(m => m is null ? "-" : $"{m.Chart} {m.Dimensions} {m.Percentage}")]),
            token => FetchAsync(clients, server, metrics, logger, token),
            exception => Failed(logger, exception, metrics.Count),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            cancellationToken);
        return (slots, reading);
    }

    /// <summary>
    /// One uncached query per metric, at the same time. A chart whose query fails is left empty; only when every query
    /// failed does the reading fail (refused or a bad answer when Netdata answered, else unreachable).
    /// </summary>
    public static async Task<NetdataReading> FetchAsync(
        IntegrationClients clients, IntegrationServer server, IReadOnlyList<NetdataMetric?> metrics, ILogger? logger, CancellationToken cancellationToken)
    {
        var client = clients.Create<NetdataClient>(ClientName, server);
        var results = await Task.WhenAll(metrics.Select(metric => QueryAsync(client, metric, logger, cancellationToken)));
        var queried = results.Where(result => result.Queried).ToList();
        if (queried.Count > 0 && queried.TrueForAll(result => result.Values is null))
        {
            var outcome = queried.Find(result => result.Status is not null) is { Status: { } status } ? Upstream.Failure(status) : UpstreamOutcome.Unreachable;
            return new NetdataReading(outcome, [.. results.Select(_ => (IReadOnlyList<double?>?)null)]);
        }

        return new NetdataReading(UpstreamOutcome.Ok, [.. results.Select(result => result.Values)]);
    }

    private static async Task<(bool Queried, HttpStatusCode? Status, IReadOnlyList<double?>? Values)> QueryAsync(
        NetdataClient client, NetdataMetric? metric, ILogger? logger, CancellationToken cancellationToken)
    {
        if (metric is null)
        {
            return (false, null, null);
        }

        try
        {
            var answer = await client.GetSeriesAsync(metric, cancellationToken);
            return (true, answer.Status, answer.Values);
        }
        catch (Exception exception)
        {
            // One chart failing (unreachable, timed out, unreadable) doesn't take the others down. Only the type is logged.
            if (logger is not null)
            {
                LogFailed(logger, exception.GetType().Name);
            }

            return (true, null, null);
        }
    }

    private static NetdataReading Failed(ILogger logger, Exception exception, int slots)
    {
        LogFailed(logger, exception.GetType().Name);
        return new NetdataReading(Upstream.OutcomeOf(exception), [.. Enumerable.Repeat((IReadOnlyList<double?>?)null, slots)]);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Netdata couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
