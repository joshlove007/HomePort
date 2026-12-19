using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.JellyStat;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.JellyStat;

internal sealed record JellyStatLibrary(string Name, string? CollectionType, long Items, long Seasons, long Episodes);

internal sealed record JellyStatCount(string Name, long Plays);

internal sealed record JellyStatPlay(string Title, string? User, string? Client, DateTimeOffset? At, long Seconds);

/// <summary>
/// What JellyStat said, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>). A list is null when
/// the settings don't show it, so it wasn't asked for.
/// </summary>
internal sealed record JellyStatReading(
    UpstreamOutcome Outcome,
    IReadOnlyList<JellyStatLibrary>? Libraries = null,
    IReadOnlyList<JellyStatCount>? Users = null,
    IReadOnlyList<JellyStatCount>? Movies = null,
    IReadOnlyList<JellyStatCount>? Shows = null,
    IReadOnlyList<JellyStatCount>? Music = null,
    IReadOnlyList<JellyStatPlay>? Recent = null);

/// <summary>The saved settings and API key, read together.</summary>
internal sealed record JellyStatSaved(JellyStatSettings Settings, string? ApiKey)
{
    public override string ToString() => "JellyStatSaved";
}

/// <summary>
/// Reads JellyStat's statistics (docs/spec/homepage.md, row 18) for the card and the compat routes: the calls the
/// settings ask for, at once, with the API key in a header.
/// </summary>
internal static partial class JellyStatFeed
{
    public const string ClientName = "jellystat";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    public static Task<JellyStatSaved> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new JellyStatSaved(
            await services.GetRequiredService<SettingsStore>().GetAsync<JellyStatSettings>(JellyStatSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(JellyStatSettings.ApiKeySecret, cancellationToken)), cancellationToken);

    public static Task<JellyStatSaved> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>
    /// Organizr's not_empty check: <c>jellyStatURL</c> (also needed for the iframe), then, for HomePort's own lists, a
    /// usable server address and <c>jellyStatApikey</c>.
    /// </summary>
    public static string? MissingSetting(JellyStatSaved saved) =>
        !IntegrationServer.TryNormalize(saved.Settings.Url, out _) ? "jellyStatURL"
        : saved.Settings.IsIframe ? null
        : saved.Settings.Server() is null ? "jellyStatInternalURL"
        : string.IsNullOrEmpty(saved.ApiKey) ? "jellyStatApikey"
        : null;

    /// <summary>The reading for the request's snapshot, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(JellyStatSaved Saved, JellyStatReading Reading)> LoadAsync(HomepageWidgetContext context)
    {
        var services = context.Services;
        var saved = await ReadSavedAsync(context);
        if (saved.Settings.Server() is not { } server || string.IsNullOrEmpty(saved.ApiKey))
        {
            return (saved, new JellyStatReading(UpstreamOutcome.Unreachable));
        }

        var settings = saved.Settings;
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(JellyStatFeed));
        var reading = await services.GetRequiredService<UpstreamCache<JellyStatReading>>().GetAsync(
            Upstream.Key(server, saved.ApiKey, Wanted(settings)),
            token => FetchAsync(clients, server, saved.ApiKey, settings, token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (saved, reading);
    }

    /// <summary>One uncached read of what <paramref name="settings"/> show. Throws when JellyStat can't be reached or read.</summary>
    public static async Task<JellyStatReading> FetchAsync(IntegrationClients clients, IntegrationServer server, string apiKey, JellyStatSettings settings, CancellationToken cancellationToken)
    {
        var client = clients.Create<JellyStatClient>(ClientName, server);
        var days = Math.Clamp(settings.Days, 1, JellyStatSettings.MaxDays);
        var max = Math.Clamp(settings.MaxItems, 1, JellyStatSettings.MaxListItems);
        var most = settings.ShowMostWatched;
        Task<JsonAnswer>? Ask(bool wanted, Func<Task<JsonAnswer>> call) => wanted ? call() : null;
        var calls = new[]
        {
            Ask(settings.ShowLibraries, () => client.GetLibraryOverviewAsync(apiKey, cancellationToken)),
            Ask(settings.ShowUsers, () => client.GetMostActiveUsersAsync(apiKey, days, cancellationToken)),
            Ask(most && settings.ShowMostWatchedMovies, () => client.GetMostViewedAsync(apiKey, days, "Movie", cancellationToken)),
            Ask(most && settings.ShowMostWatchedShows, () => client.GetMostViewedAsync(apiKey, days, "Series", cancellationToken)),
            Ask(most && settings.ShowMostListenedMusic, () => client.GetMostViewedAsync(apiKey, days, "Audio", cancellationToken)),
            Ask(settings.ShowRecentActivity, () => client.GetHistoryAsync(apiKey, max, cancellationToken)),
        };
        // Nothing to show still checks the key, so the card can say when it's wrong.
        var answers = calls.All(call => call is null)
            ? [await client.GetLibraryOverviewAsync(apiKey, cancellationToken)]
            : await Task.WhenAll(calls.OfType<Task<JsonAnswer>>());
        if (answers.Any(answer => answer.IsRejected))
        {
            return new JellyStatReading(UpstreamOutcome.Refused);
        }

        if (answers.Any(answer => answer.Body is null))
        {
            return new JellyStatReading(UpstreamOutcome.BadAnswer);
        }

        var bodies = new JsonElement?[calls.Length];
        for (var i = 0; i < calls.Length; i++)
        {
            bodies[i] = calls[i] is { } call ? (await call).Body : null;
        }

        JsonElement? Body(int index) => bodies[index];
        return new JellyStatReading(
            UpstreamOutcome.Ok,
            Body(0) is { } libraries ? [.. Rows(libraries).Select(Library)] : null,
            Body(1) is { } users ? Counts(users) : null,
            Body(2) is { } movies ? Counts(movies) : null,
            Body(3) is { } shows ? Counts(shows) : null,
            Body(4) is { } music ? Counts(music) : null,
            Body(5) is { } history ? [.. Plays(history)] : null);
    }

    /// <summary>The settings a reading depends on, for the cache key.</summary>
    private static string Wanted(JellyStatSettings s) => string.Join(',', s.Days, s.MaxItems, s.ShowLibraries, s.ShowUsers, s.ShowMostWatched,
        s.ShowMostWatchedMovies, s.ShowMostWatchedShows, s.ShowMostListenedMusic, s.ShowRecentActivity);

    /// <summary>The rows of a list answer. Throws when it isn't a list.</summary>
    internal static IEnumerable<JsonElement> Rows(JsonElement body) =>
        body.ValueKind == JsonValueKind.Array
            ? body.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object).Take(1000)
            : throw new JsonException("Not a list.");

    private static JellyStatLibrary Library(JsonElement row) =>
        new(ArrJson.Text(row, "Name") ?? "Library", ArrJson.Text(row, "CollectionType"), Count(row, "Library_Count"), Count(row, "Season_Count"), Count(row, "Episode_Count"));

    private static List<JellyStatCount> Counts(JsonElement body) =>
        [.. Rows(body).Select(row => new JellyStatCount(ArrJson.Text(row, "Name") ?? "Unknown", Count(row, "Plays")))];

    /// <summary><c>getHistory</c>: <c>{"results": [...]}</c> pages (older JellyStat: the list itself).</summary>
    private static IEnumerable<JellyStatPlay> Plays(JsonElement body)
    {
        var rows = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("results", out var results) ? results : body;
        foreach (var row in Rows(rows))
        {
            var title = ArrJson.Text(row, "FullName") ?? Episode(row) ?? ArrJson.Text(row, "NowPlayingItemName") ?? "Unknown";
            yield return new JellyStatPlay(title, ArrJson.Text(row, "UserName"), ArrJson.Text(row, "Client"), ArrJson.Instant(row, "ActivityDateInserted"),
                Count(row, "PlaybackDuration"));
        }
    }

    private static string? Episode(JsonElement row) =>
        ArrJson.Text(row, "SeriesName") is { } series && ArrJson.Text(row, "NowPlayingItemName") is { } name ? $"{series}: {name}" : null;

    /// <summary>A count JellyStat may send as a number or, from PostgreSQL's bigint, as a numeric string. Never negative.</summary>
    internal static long Count(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value))
        {
            return 0;
        }

        var number = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var d) && double.IsFinite(d) => d,
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) => d,
            _ => 0,
        };
        return number <= 0 ? 0 : number >= long.MaxValue ? long.MaxValue : (long)number;
    }

    private static JellyStatReading Failed(ILogger logger, Exception exception)
    {
        LogFailed(logger, exception.GetType().Name);
        return new JellyStatReading(Upstream.OutcomeOf(exception));
    }

    /// <summary>An item id JellyStat (Jellyfin) uses: 32 hex digits, with or without dashes.</summary>
    internal static bool IsItemId(string? id) =>
        id is { Length: >= 1 and <= 64 } && id.All(c => char.IsAsciiHexDigit(c) || c == '-');

    [LoggerMessage(Level = LogLevel.Warning, Message = "JellyStat couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
