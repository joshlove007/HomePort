using HomePort.Integrations;
using HomePort.Integrations.Indexers;
using HomePort.Integrations.Jackett;
using HomePort.Web.Homepage.Widgets.Indexers;

namespace HomePort.Web.Homepage.Widgets.Jackett;

/// <summary>Jackett's configured indexers, shared by every viewer for a few minutes (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record JackettReading(UpstreamOutcome Outcome, IReadOnlyList<JackettIndexer> Indexers);

/// <summary>Reads the indexer list the card shows above its search, with the saved settings and API key.</summary>
internal static partial class JackettFeed
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(30);

    public const int MaxChips = 40;

    public static async Task<(IndexerSettings Settings, JackettReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var services = context.Services;
        var (settings, apiKey) = await IndexerSource.ReadSavedAsync(context, IndexerApp.Jackett);
        if (settings.Server() is not { } server || string.IsNullOrEmpty(apiKey))
        {
            return (settings, new JackettReading(UpstreamOutcome.Unreachable, []));
        }

        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(JackettFeed));
        var reading = await services.GetRequiredService<UpstreamCache<JackettReading>>().GetAsync(
            Upstream.Key(server, apiKey),
            token => FetchAsync(clients.Create<JackettClient>(IndexerApp.Jackett.ClientName, server), apiKey, token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (settings, reading);
    }

    /// <summary>The card: the indexers Jackett searches, or the refused key. Anything else failing is thrown (502).</summary>
    public static object Card(JackettReading reading)
    {
        if (reading.Outcome is UpstreamOutcome.BadAnswer or UpstreamOutcome.Unreachable)
        {
            throw new HttpRequestException("Jackett didn't return its indexers.");
        }

        if (reading.Outcome == UpstreamOutcome.Refused)
        {
            return new { failure = HomepageCardFailure.Credentials, problem = "Jackett didn't accept the API key." };
        }

        var indexers = reading.Indexers.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new
        {
            summary = indexers.Count == 0 ? "Jackett has no indexers set up yet." : $"Searches {indexers.Count} indexer{(indexers.Count == 1 ? "" : "s")}",
            indexers = indexers.Take(MaxChips).Select(i => new { name = i.Name, label = i.Kind is null ? i.Name : $"{i.Name} ({i.Kind})" }).ToList(),
            more = indexers.Count > MaxChips ? $"and {indexers.Count - MaxChips} more" : null,
        };
    }

    private static async Task<JackettReading> FetchAsync(JackettClient client, string apiKey, CancellationToken cancellationToken)
    {
        if (!IndexerSource.IsUsableKey(apiKey))
        {
            return new JackettReading(UpstreamOutcome.Refused, []);
        }

        var answer = await client.GetIndexersAsync(apiKey, cancellationToken);
        return answer.Indexers is { } indexers ? new JackettReading(UpstreamOutcome.Ok, indexers) : new JackettReading(Upstream.Failure(answer.Status), []);
    }

    private static JackettReading Failed(ILogger logger, Exception exception)
    {
        // Jackett takes the API key in the query string, so the exception's text can hold it; only the type is logged.
        LogFailed(logger, exception.GetType().Name);
        return new JackettReading(Upstream.OutcomeOf(exception), []);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Jackett couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
