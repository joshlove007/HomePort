using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Emby;
using HomePort.Integrations.EmbyLiveTv;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Emby;

namespace HomePort.Web.Homepage.Widgets.EmbyLiveTv;

/// <summary>A recording or a scheduled one, as Emby lists them; times are UTC.</summary>
internal sealed record LiveTvEntry(string Name, string? EpisodeTitle, string? Channel, DateTimeOffset? Start, DateTimeOffset? End, string? Status, bool Series);

/// <summary>What Emby's Live TV said, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record LiveTvReading(
    UpstreamOutcome Outcome, bool Enabled, IReadOnlyList<LiveTvEntry> Recordings, IReadOnlyList<LiveTvEntry> Timers, int SeriesTimers)
{
    public static LiveTvReading Failed(UpstreamOutcome outcome) => new(outcome, false, [], [], 0);
}

/// <summary>The card's settings, the Emby widget's connection and its API key, read together.</summary>
internal sealed record LiveTvSaved(EmbyLiveTvSettings Settings, EmbySettings Emby, string? ApiKey)
{
    public IntegrationServer? Server() => IntegrationServer.Create(Emby.Url, Emby.DisableCertCheck, Emby.UseCustomCertificate);

    public override string ToString() => "LiveTvSaved";
}

/// <summary>
/// Reads Emby's Live TV (docs/spec/homepage.md, row 17) with the Emby widget's server and API key: whether it's set up,
/// the recordings (in progress and finished), the scheduled recordings and the series recordings.
/// </summary>
internal static partial class EmbyLiveTvFeed
{
    public const string ClientName = "embylivetvtracker";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    public static Task<LiveTvSaved> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        return SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new LiveTvSaved(
            await store.GetAsync<EmbyLiveTvSettings>(EmbyLiveTvSettings.Section, cancellationToken),
            await store.GetAsync<EmbySettings>(EmbySettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(EmbySettings.ApiKeySecret, cancellationToken)), cancellationToken);
    }

    public static Task<LiveTvSaved> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>Organizr's not_empty check: Emby's URL, then its API key.</summary>
    public static string? MissingSetting(LiveTvSaved saved) =>
        saved.Server() is null ? EmbyWidget.App.UrlKey
        : string.IsNullOrEmpty(saved.ApiKey) ? EmbyWidget.App.ApiKeyKey
        : null;

    /// <summary>The reading for the request's snapshot, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(LiveTvSaved Saved, LiveTvReading Reading)> LoadAsync(HomepageWidgetContext context)
    {
        var services = context.Services;
        var saved = await ReadSavedAsync(context);
        if (saved.Server() is not { } server || string.IsNullOrEmpty(saved.ApiKey))
        {
            return (saved, LiveTvReading.Failed(UpstreamOutcome.Unreachable));
        }

        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(EmbyLiveTvFeed));
        var reading = await services.GetRequiredService<UpstreamCache<LiveTvReading>>().GetAsync(
            Upstream.Key(server, saved.ApiKey),
            token => FetchAsync(clients, server, saved.ApiKey, token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (saved, reading);
    }

    /// <summary>One uncached read: the four lists at once. Throws when Emby can't be reached or answers what can't be read.</summary>
    public static async Task<LiveTvReading> FetchAsync(IntegrationClients clients, IntegrationServer server, string apiKey, CancellationToken cancellationToken)
    {
        var client = clients.Create<EmbyLiveTvClient>(ClientName, server);
        var info = client.GetInfoAsync(apiKey, cancellationToken);
        var recordings = client.GetRecordingsAsync(apiKey, cancellationToken);
        var timers = client.GetTimersAsync(apiKey, cancellationToken);
        var series = client.GetSeriesTimersAsync(apiKey, cancellationToken);
        var answers = await Task.WhenAll(info, recordings, timers, series);
        if (answers.Any(answer => answer.IsRejected))
        {
            return LiveTvReading.Failed(UpstreamOutcome.Refused);
        }

        if (answers.Any(answer => answer.Body is null))
        {
            return LiveTvReading.Failed(UpstreamOutcome.BadAnswer);
        }

        var infoBody = answers[0].Body!.Value;
        if (infoBody.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Not Live TV info.");
        }

        var seriesBody = answers[3].Body!.Value;
        return new LiveTvReading(UpstreamOutcome.Ok, ArrJson.Flag(infoBody, "IsEnabled"),
            [.. Items(answers[1].Body!.Value).Select(Entry)], [.. Items(answers[2].Body!.Value).Select(Entry)],
            (int)Math.Clamp(ArrJson.Whole(seriesBody, "TotalRecordCount") ?? Items(seriesBody).Count(), 0, int.MaxValue));
    }

    /// <summary>The <c>Items</c> of a list answer. Throws when it isn't one.</summary>
    internal static IEnumerable<JsonElement> Items(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Take(EmbyLiveTvClient.RecordingsLimit * 5)
            : throw new JsonException("Not a list.");

    /// <summary>A recording or timer; a timer keeps its episode title in <c>ProgramInfo</c>.</summary>
    private static LiveTvEntry Entry(JsonElement item)
    {
        var program = ArrJson.Object(item, "ProgramInfo");
        return new LiveTvEntry(
            ArrJson.Text(item, "Name") ?? ArrJson.Text(program, "Name") ?? "Untitled",
            ArrJson.Text(item, "EpisodeTitle") ?? ArrJson.Text(program, "EpisodeTitle"),
            ArrJson.Text(item, "ChannelName"),
            ArrJson.Instant(item, "StartDate"),
            ArrJson.Instant(item, "EndDate"),
            ArrJson.Text(item, "Status"),
            ArrJson.Text(item, "SeriesTimerId") is not null || ArrJson.Flag(item, "IsSeries") || ArrJson.Flag(program, "IsSeries"));
    }

    private static LiveTvReading Failed(ILogger logger, Exception exception)
    {
        LogFailed(logger, exception.GetType().Name);
        return LiveTvReading.Failed(Upstream.OutcomeOf(exception));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Emby Live TV couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
