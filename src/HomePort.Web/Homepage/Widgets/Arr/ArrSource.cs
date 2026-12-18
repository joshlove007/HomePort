using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>How one server's read went.</summary>
internal enum ArrOutcome
{
    Ok,

    /// <summary>The API key was refused (401/403), or the key in this server's place can't be sent.</summary>
    Rejected,

    /// <summary>There's no API key in this server's place of the key list; nothing was sent.</summary>
    NotConfigured,

    /// <summary>It answered, but not with what the API documents (another status, not JSON, too big, undecodable).</summary>
    BadAnswer,

    /// <summary>No answer: a bad URL, the connection, TLS or the timeout.</summary>
    Unreachable,
}

/// <summary>
/// What every configured server gave, in order, and the items of those that answered. <see cref="Reported"/> is how
/// many items the servers said they have in all (a queue's <c>totalRecords</c>), when they said.
/// </summary>
internal sealed record ArrResult<T>(IReadOnlyList<ArrOutcome> Servers, IReadOnlyList<T> Items, long? Reported = null, IReadOnlyList<int>? Places = null)
{
    /// <summary>
    /// The number people know server <paramref name="i"/> of <see cref="Servers"/> by: its place in the URL list, counting
    /// from 1 and counting empty places (<see cref="Places"/>), as the log names it.
    /// </summary>
    public int NumberOf(int i) => (Places is { } places && i < places.Count ? places[i] : i) + 1;

    public bool AnyOk => Servers.Contains(ArrOutcome.Ok);

    /// <summary>How many items there are in all: what the servers reported, never fewer than <see cref="Items"/>.</summary>
    public long Total => Math.Max(Reported ?? 0, Items.Count);

    public int Failed => Servers.Count(outcome => outcome != ArrOutcome.Ok);

    /// <summary>The failure to report when nothing worked: a refused key says the most, then a bad answer.</summary>
    public ArrOutcome Failure =>
        Servers.Contains(ArrOutcome.Rejected) ? ArrOutcome.Rejected
        : Servers.Contains(ArrOutcome.NotConfigured) ? ArrOutcome.NotConfigured
        : Servers.Contains(ArrOutcome.BadAnswer) ? ArrOutcome.BadAnswer
        : ArrOutcome.Unreachable;
}

/// <summary>
/// A configured server: its position in the URL list, where it is (null for an unusable URL) and the API key in the
/// same position of the key list (null when that place is empty).
/// </summary>
internal sealed record ArrServer(int Index, IntegrationServer? Server, string? Token);

/// <summary>The saved settings, API key(s) and calendar window, read together.</summary>
internal sealed record ArrSaved(ArrSettings Settings, string? Token, CalendarWindowSettings Window);

/// <summary>Reads an app's calendar and queue with the saved settings, for the cards, the compat routes and the admin page.</summary>
internal static partial class ArrSource
{
    /// <summary>The most servers one app may list; more are ignored.</summary>
    public const int MaxServers = 5;

    /// <summary>The most events one app's calendar answer holds (Organizr's <c>calendarLimit</c> default).</summary>
    public const int MaxEvents = 1000;

    public const int MaxQueueItems = ArrClient.QueuePageSize;

    /// <summary>
    /// The saved settings, API key(s) and window, as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when
    /// this returns, so a key is never paired with another save's URL.
    /// </summary>
    public static Task<ArrSaved> ReadSavedAsync(IServiceProvider services, ArrApp app, CancellationToken cancellationToken)
    {
        var settings = services.GetRequiredService<SettingsStore>();
        return SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new ArrSaved(
            await settings.GetAsync<ArrSettings>(app.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(app.TokenSecret, cancellationToken),
            await settings.GetAsync<CalendarWindowSettings>(CalendarWindowSettings.Section, cancellationToken)), cancellationToken);
    }

    /// <summary>
    /// The saved settings for a data route that passed the gate (<paramref name="context"/>'s item is the calendar or the
    /// queue card): the item, the settings, the key(s) and the window are read as one snapshot and the gate is checked
    /// again on it (<see cref="HomepageGateSnapshot"/>), so an app is only ever asked with settings the caller passed the
    /// gate with. Load nothing when there's a failure.
    /// </summary>
    public static Task<(ArrSaved Saved, HomepageGateFailure? Failure)> ReadGatedAsync(HomepageWidgetContext context, ArrApp app)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.Services;
        var settings = services.GetRequiredService<SettingsStore>();
        return HomepageGateSnapshot.ReadAsync(context, async () => new ArrSaved(
            await settings.GetAsync<ArrSettings>(app.Section, context.Aborted),
            await services.GetRequiredService<SecretStore>().GetAsync(app.TokenSecret, context.Aborted),
            await settings.GetAsync<CalendarWindowSettings>(CalendarWindowSettings.Section, context.Aborted)),
            saved => MissingSetting(app, saved.Settings, saved.Token));
    }

    /// <summary>Organizr's not_empty check: the URL, then the API key.</summary>
    public static string? MissingSetting(ArrApp app, ArrSettings settings, string? token) =>
        !ArrSettings.HasAny(settings.Url) ? app.UrlKey
        : !ArrSettings.HasAny(token) ? app.TokenKey
        : null;

    /// <summary>
    /// The servers to call: each URL in the first <see cref="MaxServers"/> places of the list, with the API key in the same
    /// place of the key list (Organizr's lists pair up by position; an empty place pairs with nothing).
    /// </summary>
    public static IReadOnlyList<ArrServer> Servers(ArrSettings settings, string? token)
    {
        var tokens = ArrSettings.Positions(token);
        return [.. settings.Urls().Take(MaxServers)
            .Select((url, index) => (Url: url, Index: index))
            .Where(place => place.Url.Length > 0)
            .Select(place => new ArrServer(
                place.Index,
                IntegrationServer.Create(place.Url, settings.DisableCertCheck, settings.UseCustomCertificate),
                place.Index < tokens.Count && tokens[place.Index].Length > 0 ? tokens[place.Index] : null))];
    }

    /// <summary>The calendar in the saved window, merged over the servers and sorted by start, shared through <see cref="ArrFeed"/>.</summary>
    public static async Task<(CalendarWindow Window, ArrResult<CalendarEvent> Result)> CalendarAsync(IServiceProvider services, ArrApp app, ArrSaved saved, CancellationToken cancellationToken)
    {
        var time = services.GetRequiredService<TimeProvider>();
        var window = CalendarWindow.For(time.GetUtcNow(), time.LocalTimeZone, saved.Window.PastDays, saved.Window.FutureDays);
        var settings = saved.Settings;
        var servers = Servers(settings, saved.Token);
        var (start, end) = window.Query;
        bool? unmonitored = app.HasUnmonitored ? settings.Unmonitored : null;
        var key = $"{Key(settings, saved.Token)}|{start:O}|{end:O}|{unmonitored}|{settings.CinemaRelease}{settings.DigitalRelease}{settings.PhysicalRelease}";

        var result = await services.GetRequiredService<ArrFeed>().GetAsync($"{app.Id}.calendar", key, token => ReadAsync(
            services, app, servers,
            (client, apiKey, ct) => client.GetCalendarAsync(app.Kind, apiKey, start, end, unmonitored, ct),
            (index, body) => ArrCalendar.Events(app, settings, index, body).Where(window.Contains),
            token), cancellationToken);
        return (window, result with { Items = NearestToToday(result.Items, window, MaxEvents) });
    }

    /// <summary>
    /// The events sorted by start, at most <paramref name="max"/> of them, keeping those nearest today: today and later
    /// first, then the most recent past ones, so a long look back never pushes what's coming off the list.
    /// </summary>
    internal static List<CalendarEvent> NearestToToday(IEnumerable<CalendarEvent> events, CalendarWindow window, int max)
    {
        var zone = window.Zone;
        var sorted = events
            .OrderBy(calendarEvent => calendarEvent.StartsAt(zone))
            .ThenBy(calendarEvent => calendarEvent.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var upcoming = sorted.Where(calendarEvent => calendarEvent.Day(zone) >= window.Today).Take(max).ToList();
        var past = sorted.Where(calendarEvent => calendarEvent.Day(zone) < window.Today).TakeLast(max - upcoming.Count);
        return [.. past, .. upcoming];
    }

    /// <summary>The download queue, merged over the servers, shared through <see cref="ArrFeed"/>.</summary>
    public static async Task<ArrResult<ArrQueueItem>> QueueAsync(IServiceProvider services, ArrApp app, ArrSaved saved, CancellationToken cancellationToken)
    {
        var servers = Servers(saved.Settings, saved.Token);
        var result = await services.GetRequiredService<ArrFeed>().GetAsync($"{app.Id}.queue", Key(saved.Settings, saved.Token), token => ReadAsync(
            services, app, servers,
            (client, apiKey, ct) => client.GetQueueAsync(app.Kind, apiKey, ct),
            (index, body) => ArrQueue.Items(app, index, body),
            token), cancellationToken);
        // Capped after counting: a server that sent no totalRecords is still counted with everything it sent.
        return result with { Items = [.. result.Items.Take(MaxQueueItems)], Reported = result.Total };
    }

    /// <summary>A connection test of <paramref name="settings"/> (saved or not): one uncached call to every server.</summary>
    public static Task<ArrResult<JsonElement>> TestAsync(IServiceProvider services, ArrApp app, ArrSettings settings, string? token, CancellationToken cancellationToken) =>
        ReadAsync<JsonElement>(services, app, Servers(settings, token),
            (client, apiKey, ct) => client.GetRootFoldersAsync(app.Kind, apiKey, ct),
            // The documented answer is a list of root folders; anything else (null, an error object) isn't the app.
            (_, body) => body.ValueKind == JsonValueKind.Array ? [] : throw new JsonException("Not a root folder list."),
            cancellationToken);

    /// <summary>
    /// Calls every server at once and keeps what each gave. Nothing is thrown: whatever goes wrong with a server
    /// (transport, timeout, an answer that can't be read) is its outcome, and only the exception's type is logged.
    /// </summary>
    private static async Task<ArrResult<T>> ReadAsync<T>(
        IServiceProvider services, ArrApp app, IReadOnlyList<ArrServer> servers,
        Func<ArrClient, string, CancellationToken, Task<ArrReply>> call, Func<int, JsonElement, IEnumerable<T>> read, CancellationToken cancellationToken)
    {
        // Everything taken from the request's services is taken now, before the first wait: a shared read can outlive the request.
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ArrSource));
        var reads = servers.Select(server => OneAsync(
            server.Server is null ? null : clients.Create<ArrClient>(app.ClientName, server.Server), server, app, call, read, logger, cancellationToken)).ToList();
        var results = await Task.WhenAll(reads);
        var reported = results.Any(r => r.Reported is not null) ? results.Sum(r => r.Reported ?? r.Items.Count) : (long?)null;
        return new ArrResult<T>([.. results.Select(r => r.Outcome)], [.. results.SelectMany(r => r.Items)], reported, [.. servers.Select(s => s.Index)]);
    }

    private static async Task<(ArrOutcome Outcome, IReadOnlyList<T> Items, long? Reported)> OneAsync<T>(
        ArrClient? client, ArrServer server, ArrApp app, Func<ArrClient, string, CancellationToken, Task<ArrReply>> call,
        Func<int, JsonElement, IEnumerable<T>> read, ILogger logger, CancellationToken cancellationToken)
    {
        if (client is null)
        {
            return (ArrOutcome.Unreachable, [], null);
        }

        if (string.IsNullOrEmpty(server.Token))
        {
            return (ArrOutcome.NotConfigured, [], null);
        }

        if (!ArrClient.IsUsableKey(server.Token))
        {
            return (ArrOutcome.Rejected, [], null);
        }

        try
        {
            var reply = await call(client, server.Token!, cancellationToken);
            if (reply.IsRejected)
            {
                LogRefused(logger, app.Name, server.Index + 1);
                return (ArrOutcome.Rejected, [], null);
            }

            if (reply.Body is not { } body)
            {
                LogBadAnswer(logger, app.Name, server.Index + 1, (int)reply.Status);
                return (ArrOutcome.BadAnswer, [], null);
            }

            // No cap per server: the merged list is capped once, after sorting. Each body is already bounded in size.
            var items = read(server.Index, body).ToList();
            return (ArrOutcome.Ok, items, ArrJson.Whole(body, "totalRecords") is { } total ? Math.Clamp(total, items.Count, int.MaxValue) : null);
        }
        catch (Exception exception)
        {
            // The text can carry the URL; the type says enough. A timeout is this read's own, never a viewer leaving.
            LogFailed(logger, app.Name, server.Index + 1, exception.GetType().Name);
            return (exception is HttpRequestException or OperationCanceledException or IOException ? ArrOutcome.Unreachable : ArrOutcome.BadAnswer, [], null);
        }
    }

    /// <summary>The servers, certificate checks and API key, for the cache key. The key is hashed, never kept as it is.</summary>
    private static string Key(ArrSettings settings, string? token)
    {
        var servers = string.Join(',', Servers(settings, token).Select(s => $"{s.Index}={s.Server?.BaseUri.AbsoluteUri ?? "-"}"));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty)));
        return $"{servers}|{settings.DisableCertCheck}|{settings.UseCustomCertificate}|{hash}";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{App} server {Server} refused the API key.")]
    private static partial void LogRefused(ILogger logger, string app, int server);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{App} server {Server} answered {Status} without a readable result.")]
    private static partial void LogBadAnswer(ILogger logger, string app, int server, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{App} server {Server} couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string app, int server, string error);
}
