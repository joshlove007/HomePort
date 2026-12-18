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

    /// <summary>The API key was refused (401/403), or there's no usable key for this server.</summary>
    Rejected,

    /// <summary>It answered, but not with what the API documents (another status, not JSON, too big, undecodable).</summary>
    BadAnswer,

    /// <summary>No answer: a bad URL, the connection, TLS or the timeout.</summary>
    Unreachable,
}

/// <summary>What every configured server gave, in order, and the items of those that answered.</summary>
internal sealed record ArrResult<T>(IReadOnlyList<ArrOutcome> Servers, IReadOnlyList<T> Items)
{
    public bool AnyOk => Servers.Contains(ArrOutcome.Ok);

    public int Failed => Servers.Count(outcome => outcome != ArrOutcome.Ok);

    /// <summary>The failure to report when nothing worked: a refused key says the most, then a bad answer.</summary>
    public ArrOutcome Failure =>
        Servers.Contains(ArrOutcome.Rejected) ? ArrOutcome.Rejected
        : Servers.Contains(ArrOutcome.BadAnswer) ? ArrOutcome.BadAnswer
        : ArrOutcome.Unreachable;
}

/// <summary>A configured server: its position in the URL list, where it is (null for an unusable URL) and its API key.</summary>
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

    public const int MaxQueueItems = 500;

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

    /// <summary>Organizr's not_empty check: the URL, then the API key.</summary>
    public static string? MissingSetting(ArrApp app, ArrSettings settings, string? token) =>
        settings.Urls().Count == 0 ? app.UrlKey
        : ArrSettings.SplitList(token).Count == 0 ? app.TokenKey
        : null;

    /// <summary>The servers to call: each URL with the API key in the same position (Organizr's lists), at most <see cref="MaxServers"/>.</summary>
    public static IReadOnlyList<ArrServer> Servers(ArrSettings settings, string? token)
    {
        var tokens = ArrSettings.SplitList(token);
        return [.. settings.Urls().Take(MaxServers).Select((url, index) => new ArrServer(
            index,
            IntegrationServer.Create(url, settings.DisableCertCheck, settings.UseCustomCertificate),
            index < tokens.Count ? tokens[index] : null))];
    }

    /// <summary>The calendar in the saved window, merged over the servers and sorted by start, shared through <see cref="ArrFeed"/>.</summary>
    public static async Task<(CalendarWindow Window, ArrResult<CalendarEvent> Result)> CalendarAsync(IServiceProvider services, ArrApp app, CancellationToken cancellationToken)
    {
        var saved = await ReadSavedAsync(services, app, cancellationToken);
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
    public static async Task<ArrResult<ArrQueueItem>> QueueAsync(IServiceProvider services, ArrApp app, CancellationToken cancellationToken)
    {
        var saved = await ReadSavedAsync(services, app, cancellationToken);
        var servers = Servers(saved.Settings, saved.Token);
        var result = await services.GetRequiredService<ArrFeed>().GetAsync($"{app.Id}.queue", Key(saved.Settings, saved.Token), token => ReadAsync(
            services, app, servers,
            (client, apiKey, ct) => client.GetQueueAsync(app.Kind, apiKey, ct),
            (index, body) => ArrQueue.Items(app, index, body),
            token), cancellationToken);
        return result with { Items = [.. result.Items.Take(MaxQueueItems)] };
    }

    /// <summary>A connection test of <paramref name="settings"/> (saved or not): one uncached call to every server.</summary>
    public static Task<ArrResult<JsonElement>> TestAsync(IServiceProvider services, ArrApp app, ArrSettings settings, string? token, CancellationToken cancellationToken) =>
        ReadAsync<JsonElement>(services, app, Servers(settings, token),
            (client, apiKey, ct) => client.GetRootFoldersAsync(app.Kind, apiKey, ct),
            (_, _) => [],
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
        return new ArrResult<T>([.. results.Select(r => r.Outcome)], [.. results.SelectMany(r => r.Items)]);
    }

    private static async Task<(ArrOutcome Outcome, IReadOnlyList<T> Items)> OneAsync<T>(
        ArrClient? client, ArrServer server, ArrApp app, Func<ArrClient, string, CancellationToken, Task<ArrReply>> call,
        Func<int, JsonElement, IEnumerable<T>> read, ILogger logger, CancellationToken cancellationToken)
    {
        if (client is null)
        {
            return (ArrOutcome.Unreachable, []);
        }

        if (!ArrClient.IsUsableKey(server.Token))
        {
            return (ArrOutcome.Rejected, []);
        }

        try
        {
            var reply = await call(client, server.Token!, cancellationToken);
            if (reply.IsRejected)
            {
                LogRefused(logger, app.Name, server.Index + 1);
                return (ArrOutcome.Rejected, []);
            }

            if (reply.Body is not { } body)
            {
                LogBadAnswer(logger, app.Name, server.Index + 1, (int)reply.Status);
                return (ArrOutcome.BadAnswer, []);
            }

            // No cap per server: the merged list is capped once, after sorting. Each body is already bounded in size.
            return (ArrOutcome.Ok, read(server.Index, body).ToList());
        }
        catch (Exception exception)
        {
            // The text can carry the URL; the type says enough. A timeout is this read's own, never a viewer leaving.
            LogFailed(logger, app.Name, server.Index + 1, exception.GetType().Name);
            return (exception is HttpRequestException or OperationCanceledException or IOException ? ArrOutcome.Unreachable : ArrOutcome.BadAnswer, []);
        }
    }

    /// <summary>The servers, certificate checks and API key, for the cache key. The key is hashed, never kept as it is.</summary>
    private static string Key(ArrSettings settings, string? token)
    {
        var servers = string.Join(',', Servers(settings, token).Select(s => s.Server?.BaseUri.AbsoluteUri ?? "-"));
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
