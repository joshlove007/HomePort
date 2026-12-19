using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Integrations.Trakt;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Upcoming;

namespace HomePort.Web.Homepage.Widgets.Trakt;

/// <summary>The Trakt settings, client secret and the linked account's tokens, read together.</summary>
internal sealed record TraktSaved(TraktSettings Settings, string? ClientSecret, string? AccessToken, string? RefreshToken)
{
    public override string ToString() => "TraktSaved";
}

/// <summary>What Trakt's calendar gave, shared by every viewer for a few minutes (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record TraktReading(ArrResult<CalendarEvent> Result);

/// <summary>
/// Reads the linked account's calendar (shows and movies) for the card, the compat route and the merged calendar, in the
/// Trakt window (<c>calendarStartTrakt</c> / <c>calendarEndTrakt</c>), in pieces of at most a month, renewing the tokens
/// first when they run out (<see cref="TraktTokenKeeper"/>).
/// </summary>
internal static partial class TraktFeed
{
    public const string ClientName = "trakt";

    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(30);

    public static IntegrationServer Server { get; } = IntegrationServer.Create(TraktClient.ApiBase)!;

    /// <summary>The saved settings and secrets as one snapshot that has ended when this returns.</summary>
    public static Task<TraktSaved> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var secrets = services.GetRequiredService<SecretStore>();
        return SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new TraktSaved(
            await services.GetRequiredService<SettingsStore>().GetAsync<TraktSettings>(TraktSettings.Section, cancellationToken),
            await secrets.GetAsync(TraktSettings.ClientSecretSecret, cancellationToken),
            await secrets.GetAsync(TraktSettings.AccessTokenSecret, cancellationToken),
            await secrets.GetAsync(TraktSettings.RefreshTokenSecret, cancellationToken)), cancellationToken);
    }

    /// <summary>The request's snapshot, read inside the gate, so the card loads with what was checked.</summary>
    public static Task<TraktSaved> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>Organizr's not_empty check: the client id, then a linked account.</summary>
    public static string? MissingSetting(TraktSaved saved) =>
        string.IsNullOrWhiteSpace(saved.Settings.ClientId) ? "traktClientId"
        : string.IsNullOrEmpty(saved.AccessToken) ? "traktAccessToken"
        : null;

    /// <summary>The window: whole days in HomePort's time zone, at most <see cref="TraktSettings.MaxDays"/> either way.</summary>
    public static CalendarWindow Window(IServiceProvider services, TraktSettings settings)
    {
        var time = services.GetRequiredService<TimeProvider>();
        return CalendarWindow.For(time.GetUtcNow(), time.LocalTimeZone,
            Math.Clamp(settings.PastDays, 0, TraktSettings.MaxDays), Math.Clamp(settings.FutureDays, 0, TraktSettings.MaxDays));
    }

    /// <summary>The events of the window, sorted, from the shared cache or one read for everyone.</summary>
    public static async Task<(CalendarWindow Window, ArrResult<CalendarEvent> Result)> CalendarAsync(HomepageWidgetContext context)
    {
        var services = context.Services;
        var saved = await ReadSavedAsync(context);
        var window = Window(services, saved.Settings);
        // The read is shared and can outlive this request: it gets its services from the root, never from the request.
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var keeper = services.GetRequiredService<TraktTokenKeeper>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TraktFeed));
        var key = Upstream.Key(Server, saved.AccessToken, saved.Settings.ClientId.Trim(), CalendarEvent.DateText(window.First), CalendarEvent.DateText(window.Last), window.Zone.Id);
        var reading = await services.GetRequiredService<UpstreamCache<TraktReading>>().GetAsync(
            key,
            token => FetchAsync(scopes, keeper, saved, window, token),
            exception => Failed(logger, exception),
            result => result.Result.AnyOk ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (window, reading.Result with { Items = ArrSource.NearestToToday(reading.Result.Items, window, ArrSource.MaxEvents) });
    }

    /// <summary>Trakt's <see cref="CalendarFeed"/>, for a merged calendar.</summary>
    public static CalendarFeed Feed { get; } = new(TraktWidget.TypeId, "Trakt", async context => (await CalendarAsync(context)).Result);

    /// <summary>
    /// One uncached read of the whole window. A refused token is renewed once and the read tried again; what can't be
    /// read throws (unreachable, timed out, not a calendar), which the cache turns into a failed reading.
    /// </summary>
    internal static async Task<TraktReading> FetchAsync(IServiceScopeFactory scopes, TraktTokenKeeper keeper, TraktSaved saved, CalendarWindow window, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var clients = scope.ServiceProvider.GetRequiredService<IntegrationClients>();
        var clientId = saved.Settings.ClientId.Trim();
        var client = clients.Create<TraktClient>(ClientName, Server);
        var token = await keeper.AccessTokenAsync(saved, refused: false, cancellationToken);
        var (outcome, events) = token is null ? (ArrOutcome.Rejected, []) : await ReadWindowAsync(client, clientId, token, window, cancellationToken);
        if (outcome == ArrOutcome.Rejected && token is not null)
        {
            token = await keeper.AccessTokenAsync(saved, refused: true, cancellationToken);
            if (token is not null)
            {
                (outcome, events) = await ReadWindowAsync(client, clientId, token, window, cancellationToken);
            }
        }

        return new TraktReading(new ArrResult<CalendarEvent>([outcome], outcome == ArrOutcome.Ok ? events : []));
    }

    /// <summary>Days to ask for: a day more each side (Trakt's days are UTC), in pieces of at most a month.</summary>
    internal static IEnumerable<(DateOnly Start, int Days)> Pieces(CalendarWindow window)
    {
        var start = window.First.AddDays(-1);
        var last = window.Last.AddDays(1);
        while (start <= last)
        {
            var days = Math.Min(TraktClient.MaxCalendarDays, last.DayNumber - start.DayNumber + 1);
            yield return (start, days);
            start = start.AddDays(days);
        }
    }

    private static async Task<(ArrOutcome Outcome, IReadOnlyList<CalendarEvent> Events)> ReadWindowAsync(
        TraktClient client, string clientId, string token, CalendarWindow window, CancellationToken cancellationToken)
    {
        var calls = Pieces(window).SelectMany(piece => new[]
        {
            (Shows: true, Answer: client.GetCalendarAsync("shows", clientId, token, piece.Start, piece.Days, cancellationToken)),
            (Shows: false, Answer: client.GetCalendarAsync("movies", clientId, token, piece.Start, piece.Days, cancellationToken)),
        }).ToList();
        await Task.WhenAll(calls.Select(call => call.Answer));
        var events = new Dictionary<string, CalendarEvent>(StringComparer.Ordinal);
        foreach (var (shows, task) in calls)
        {
            var answer = await task;
            if (answer.IsRejected)
            {
                return (ArrOutcome.Rejected, []);
            }

            if (answer.Body is not { } body)
            {
                return (ArrOutcome.BadAnswer, []);
            }

            // Pieces meet at a day's edge, so an event can come twice; its id keeps one.
            foreach (var calendarEvent in (shows ? TraktCalendar.Shows(body) : TraktCalendar.Movies(body)).Where(window.Contains))
            {
                events[calendarEvent.Id] = calendarEvent;
            }
        }

        return (ArrOutcome.Ok, [.. events.Values]);
    }

    private static TraktReading Failed(ILogger logger, Exception exception)
    {
        // The exception's text can carry a URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new TraktReading(new ArrResult<CalendarEvent>([Upstream.OutcomeOf(exception) == UpstreamOutcome.Unreachable ? ArrOutcome.Unreachable : ArrOutcome.BadAnswer], []));
    }

    /// <summary>
    /// When the access token runs out, from <see cref="TraktSettings.AccessTokenExpires"/>: an ISO 8601 time (what HomePort
    /// writes), a Unix time in seconds or milliseconds, or any date .NET reads. Null when it doesn't say.
    /// </summary>
    internal static DateTimeOffset? Expiry(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            var seconds = number > 100_000_000_000 ? number / 1000 : number;
            return seconds is > 0 and < 253_402_300_799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expires)
            ? expires : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Trakt couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
