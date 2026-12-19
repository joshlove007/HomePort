using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Integrations.Indexers;

namespace HomePort.Integrations.Prowlarr;

/// <summary>An indexer as the card shows it: name, protocol, whether it's on, and when Prowlarr has it disabled after failures.</summary>
public sealed record ProwlarrIndexer(int Id, string Name, string? Protocol, bool Enabled, DateTime? DisabledUntil);

/// <summary>An indexer's numbers for the period asked: queries, grabs, failures and average response time.</summary>
public sealed record ProwlarrIndexerStats(int IndexerId, int Queries, int Grabs, int FailedQueries, int FailedGrabs, int? AverageResponseMs);

/// <summary>A health check message: <c>notice</c>, <c>warning</c> or <c>error</c>, and its text.</summary>
public sealed record ProwlarrHealthIssue(string Type, string Message);

/// <summary>
/// What Prowlarr said about its indexers: the indexer list's status, and the list when it was readable. Stats, status and
/// health are extra: a Prowlarr that doesn't answer one of them still shows its indexers.
/// </summary>
public sealed record ProwlarrOverview(
    HttpStatusCode Status,
    IReadOnlyList<ProwlarrIndexer>? Indexers,
    IReadOnlyList<ProwlarrIndexerStats> Stats,
    IReadOnlyList<ProwlarrHealthIssue> Health);

/// <summary>How handing a release to Prowlarr's download client went.</summary>
public enum ProwlarrGrabOutcome
{
    Sent,

    Refused,

    /// <summary>Prowlarr no longer has the release (its search cache lasts 30 minutes): search again.</summary>
    Expired,

    /// <summary>Prowlarr answered but didn't send it (the indexer or the download client failed).</summary>
    Failed,
}

/// <summary>
/// Prowlarr's API v1, from its public API documentation: <c>GET indexer</c>, <c>GET indexerstats</c>,
/// <c>GET indexerstatus</c>, <c>GET health</c>, <c>GET search?query=&amp;type=search</c> and <c>POST search</c> with a
/// release's <c>guid</c> and <c>indexerId</c> (a grab: Prowlarr sends it to its download client, which may be a
/// blackhole folder). The API key goes in the <c>X-Api-Key</c> header, never in a URL. Indexer definitions carry the
/// indexers' own credentials in their fields, and releases carry proxied download links with the API key in them; only
/// names, numbers and safe details links leave this class (and the guid, which the caller keeps on the server).
/// </summary>
public sealed class ProwlarrClient(HttpClient http)
{
    /// <summary>The indexer list holds every indexer's definition fields; a few MB with hundreds of indexers.</summary>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    public const int MaxResults = 500;

    public const int MaxIndexers = 1000;

    public const int MaxHealthIssues = 50;

    /// <summary>The longest guid sent back to Prowlarr.</summary>
    public const int MaxGuidLength = 4096;

    /// <summary>The indexers with their numbers since <paramref name="statsFrom"/>, their failure state and Prowlarr's health checks.</summary>
    public async Task<ProwlarrOverview> GetOverviewAsync(string apiKey, DateTime statsFrom, CancellationToken cancellationToken)
    {
        var indexers = GetAsync("api/v1/indexer", apiKey, cancellationToken);
        var status = OptionalAsync("api/v1/indexerstatus", apiKey, cancellationToken);
        var stats = OptionalAsync($"api/v1/indexerstats?startDate={Uri.EscapeDataString(statsFrom.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))}", apiKey, cancellationToken);
        var health = OptionalAsync("api/v1/health", apiKey, cancellationToken);
        await Task.WhenAll(indexers, status, stats, health);

        var (indexerStatus, indexerBody) = indexers.Result;
        if (indexerBody is not { ValueKind: JsonValueKind.Array } list)
        {
            return new ProwlarrOverview(indexerStatus, null, [], []);
        }

        var disabled = new Dictionary<int, DateTime>();
        foreach (var entry in JsonFields.Objects(status.Result))
        {
            if (JsonFields.Int(entry, "indexerId") is { } id && JsonFields.Date(entry, "disabledTill") is { } until)
            {
                disabled[id] = until;
            }
        }

        var rows = JsonFields.Objects(list)
            .Select(i => (Id: JsonFields.Int(i, "id"), Element: i))
            .Where(i => i.Id is not null)
            .Take(MaxIndexers)
            .Select(i => new ProwlarrIndexer(i.Id!.Value, JsonFields.Text(i.Element, "name", 100) ?? $"Indexer {i.Id}", JsonFields.Text(i.Element, "protocol", 20),
                JsonFields.Bool(i.Element, "enable") ?? false, disabled.TryGetValue(i.Id.Value, out var until) ? until : null))
            .ToList();
        return new ProwlarrOverview(indexerStatus, rows, Stats(stats.Result), Health(health.Result));
    }

    /// <summary>A search over every enabled indexer. Throws when Prowlarr can't be reached or doesn't finish in time.</summary>
    public async Task<IndexerSearchAnswer> SearchAsync(string apiKey, string query, CancellationToken cancellationToken)
    {
        var (status, body) = await GetAsync($"api/v1/search?query={Uri.EscapeDataString(query)}&type=search&limit=100&offset=0", apiKey, cancellationToken);
        return body is { ValueKind: JsonValueKind.Array } list
            ? new IndexerSearchAnswer(status, [.. JsonFields.Objects(list).Select(Release).OfType<IndexerRelease>().Take(MaxResults)])
            : new IndexerSearchAnswer(status, null);
    }

    /// <summary>Hands a release Prowlarr found in the last 30 minutes to its download client.</summary>
    public async Task<ProwlarrGrabOutcome> GrabAsync(string apiKey, string releaseId, int indexerId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "api/v1/search", apiKey);
        request.Content = JsonContent.Create(new { guid = releaseId, indexerId });
        var answer = await CappedResponse.SendAsync(http, request, 1024 * 1024, cancellationToken);
        return answer.Status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProwlarrGrabOutcome.Refused,
            HttpStatusCode.NotFound => ProwlarrGrabOutcome.Expired,
            _ when answer.IsSuccess => ProwlarrGrabOutcome.Sent,
            _ => ProwlarrGrabOutcome.Failed,
        };
    }

    /// <summary>An API key that can go in a header: printable ASCII, no spaces.</summary>
    public static bool IsUsableKey(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && apiKey.Length <= 512 && apiKey.All(c => c is > ' ' and < (char)127);

    private async Task<(HttpStatusCode Status, JsonElement? Body)> GetAsync(string pathAndQuery, string apiKey, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, pathAndQuery, apiKey);
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return (answer.Status, JsonFields.Parse(answer.Body));
    }

    /// <summary>
    /// A read the overview can do without (status, stats, health): its JSON, or null when Prowlarr didn't answer it in
    /// time, couldn't be reached for it or answered something else. Only the caller cancelling still throws.
    /// </summary>
    private async Task<JsonElement?> OptionalAsync(string pathAndQuery, string apiKey, CancellationToken cancellationToken)
    {
        try
        {
            var (status, body) = await GetAsync(pathAndQuery, apiKey, cancellationToken);
            return (int)status is >= 200 and <= 299 ? body : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
    private static HttpRequestMessage Request(HttpMethod method, string pathAndQuery, string apiKey)
    {
        var request = new HttpRequestMessage(method, new Uri(pathAndQuery, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static List<ProwlarrIndexerStats> Stats(JsonElement? body) =>
        body is { } stats
            ? [.. JsonFields.Objects(JsonFields.Get(stats, "indexers")).Take(MaxIndexers)
                .Where(s => JsonFields.Int(s, "indexerId") is not null)
                .Select(s => new ProwlarrIndexerStats(
                    JsonFields.Int(s, "indexerId")!.Value,
                    Count(s, "numberOfQueries"),
                    Count(s, "numberOfGrabs"),
                    Count(s, "numberOfFailedQueries"),
                    Count(s, "numberOfFailedGrabs"),
                    JsonFields.Int(s, "averageResponseTime") is >= 0 and var ms ? ms : null))]
            : [];

    private static int Count(JsonElement element, string name) => Math.Max(0, JsonFields.Int(element, name) ?? 0);

    private static List<ProwlarrHealthIssue> Health(JsonElement? body) =>
        [.. JsonFields.Objects(body)
            .Select(h => (Type: JsonFields.Text(h, "type", 20)?.ToLowerInvariant(), Message: JsonFields.Text(h, "message", 300)))
            .Where(h => h.Type is "notice" or "warning" or "error" && h.Message is not null)
            .Take(MaxHealthIssues)
            .Select(h => new ProwlarrHealthIssue(h.Type!, h.Message!))];

    private static IndexerRelease? Release(JsonElement release)
    {
        if (JsonFields.Text(release, "title") is not { } title)
        {
            return null;
        }

        var category = JsonFields.Objects(JsonFields.Get(release, "categories")).Select(c => JsonFields.Text(c, "name", 100)).FirstOrDefault(c => c is not null);
        return new IndexerRelease
        {
            Title = title,
            Indexer = JsonFields.Text(release, "indexer", 100),
            IndexerId = JsonFields.Int(release, "indexerId") is > 0 and var id ? id : null,
            Category = category,
            Size = JsonFields.Long(release, "size") is >= 0 and var size ? size : null,
            Seeders = JsonFields.Int(release, "seeders") is >= 0 and var seeders ? seeders : null,
            Peers = JsonFields.Int(release, "leechers") is >= 0 and var peers ? peers : null,
            Grabs = JsonFields.Int(release, "grabs") is >= 0 and var grabs ? grabs : null,
            Published = JsonFields.Date(release, "publishDate"),
            Protocol = JsonFields.Text(release, "protocol", 20)?.ToLowerInvariant(),
            DetailsUrl = IndexerLinks.SafeDetails(JsonFields.Text(release, "infoUrl", IndexerLinks.MaxUrlLength)),
            ReleaseId = JsonFields.Get(release, "guid") is { ValueKind: JsonValueKind.String } raw && raw.GetString() is { Length: > 0 and <= MaxGuidLength } guid ? guid : null,
        };
    }
}
