using HomePort.Integrations;
using HomePort.Integrations.Indexers;
using HomePort.Integrations.Prowlarr;
using HomePort.Web.Homepage.Widgets.Indexers;

namespace HomePort.Web.Homepage.Widgets.Prowlarr;

/// <summary>What Prowlarr said about its indexers, shared by every viewer for a minute (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record ProwlarrReading(UpstreamOutcome Outcome, ProwlarrOverview? Overview);

/// <summary>Reads the indexers, their numbers for the last week, their failures and Prowlarr's health checks.</summary>
internal static partial class ProwlarrFeed
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(30);

    /// <summary>The period the card's numbers cover.</summary>
    public const int StatsDays = 7;

    public const int MaxRows = 25;

    public const int MaxHealth = 10;

    public static async Task<(IndexerSettings Settings, ProwlarrReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var services = context.Services;
        var (settings, apiKey) = await IndexerSource.ReadSavedAsync(context, IndexerApp.Prowlarr);
        if (settings.Server() is not { } server || string.IsNullOrEmpty(apiKey))
        {
            return (settings, new ProwlarrReading(UpstreamOutcome.Unreachable, null));
        }

        var clients = services.GetRequiredService<IntegrationClients>();
        var time = services.GetRequiredService<TimeProvider>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ProwlarrFeed));
        var reading = await services.GetRequiredService<UpstreamCache<ProwlarrReading>>().GetAsync(
            Upstream.Key(server, apiKey),
            token => FetchAsync(clients.Create<ProwlarrClient>(IndexerApp.Prowlarr.ClientName, server), apiKey, time.GetUtcNow().UtcDateTime.AddDays(-StatsDays), token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (settings, reading);
    }

    /// <summary>
    /// The card: a summary, Prowlarr's health warnings and the indexers, failing ones first, with their numbers for the
    /// last week. A refused key is the card's <c>failure</c>; anything else failing is thrown (502).
    /// </summary>
    public static object Card(ProwlarrReading reading, DateTime now)
    {
        if (reading.Outcome == UpstreamOutcome.Refused)
        {
            return new { failure = HomepageCardFailure.Credentials, problem = "Prowlarr didn't accept the API key." };
        }

        if (reading.Overview is not { Indexers: { } indexers } overview)
        {
            throw new HttpRequestException("Prowlarr didn't return its indexers.");
        }

        var stats = overview.Stats.GroupBy(s => s.IndexerId).ToDictionary(g => g.Key, g => g.First());
        var rows = indexers
            .Select(i => (Indexer: i, Failing: i.Enabled && i.DisabledUntil > now))
            .OrderBy(i => i.Failing ? 0 : i.Indexer.Enabled ? 1 : 2)
            .ThenBy(i => i.Indexer.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var failing = rows.Count(r => r.Failing);
        var on = rows.Count(r => r.Indexer.Enabled);
        var summary = $"{rows.Count} indexer{(rows.Count == 1 ? "" : "s")} · {on} on";
        return new
        {
            summary = failing > 0 ? $"{summary} · {failing} failing" : summary,
            empty = rows.Count == 0,
            health = overview.Health.Where(h => h.Type is "warning" or "error").Take(MaxHealth)
                .Select(h => new { message = h.Message, error = h.Type == "error" }).ToList(),
            indexers = rows.Take(MaxRows).Select(r => Row(r.Indexer, r.Failing, stats.GetValueOrDefault(r.Indexer.Id))).ToList(),
            more = rows.Count > MaxRows ? $"and {rows.Count - MaxRows} more" : null,
            period = $"Numbers for the last {StatsDays} days",
        };
    }

    private static object Row(ProwlarrIndexer indexer, bool failing, ProwlarrIndexerStats? stats)
    {
        var status = failing ? "Failing" : indexer.Enabled ? "OK" : "Off";
        var meta = new List<string>();
        if (stats is not null)
        {
            meta.Add(Count(stats.Queries, "query", "queries"));
            meta.Add(Count(stats.Grabs, "grab", "grabs"));
            if (stats.FailedQueries + stats.FailedGrabs > 0)
            {
                meta.Add($"{stats.FailedQueries + stats.FailedGrabs} failed");
            }

            if (stats.AverageResponseMs is { } ms && stats.Queries > 0)
            {
                meta.Add($"{ms} ms");
            }
        }

        var text = string.Join(" · ", meta);
        return new
        {
            name = indexer.Name,
            status,
            failing,
            off = !indexer.Enabled,
            usenet = indexer.Protocol == "usenet",
            meta = text,
            label = text.Length > 0 ? $"{indexer.Name}: {status}, {text}" : $"{indexer.Name}: {status}",
        };
    }

    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    private static async Task<ProwlarrReading> FetchAsync(ProwlarrClient client, string apiKey, DateTime statsFrom, CancellationToken cancellationToken)
    {
        if (!IndexerSource.IsUsableKey(apiKey))
        {
            return new ProwlarrReading(UpstreamOutcome.Refused, null);
        }

        var overview = await client.GetOverviewAsync(apiKey, statsFrom, cancellationToken);
        return overview.Indexers is not null ? new ProwlarrReading(UpstreamOutcome.Ok, overview) : new ProwlarrReading(Upstream.Failure(overview.Status), null);
    }

    private static ProwlarrReading Failed(ILogger logger, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new ProwlarrReading(Upstream.OutcomeOf(exception), null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prowlarr couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
