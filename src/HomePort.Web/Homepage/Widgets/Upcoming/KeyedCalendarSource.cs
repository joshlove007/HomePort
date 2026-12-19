using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Upcoming;

/// <summary>The saved settings, API key list and calendar window of a <see cref="KeyedCalendarApp"/>, read together.</summary>
internal sealed record KeyedSaved(ServerListSettings Settings, string? Token, CalendarWindowSettings Window);

/// <summary>
/// Reads a <see cref="KeyedCalendarApp"/>'s calendar for the card, the compat route and the merged calendar: every
/// configured server at once (at most <see cref="ArrSource.MaxServers"/>, keys paired by position as for Sonarr), in the
/// shared calendar window (<c>homepage.calendar</c>), shared among viewers through <see cref="ArrFeed"/>.
/// </summary>
internal static partial class KeyedCalendarSource
{
    /// <summary>The settings, key list and window as one snapshot that has ended when this returns.</summary>
    public static Task<KeyedSaved> ReadSavedAsync(IServiceProvider services, KeyedCalendarApp app, CancellationToken cancellationToken)
    {
        var settings = services.GetRequiredService<SettingsStore>();
        return SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new KeyedSaved(
            await settings.GetAsync<ServerListSettings>(app.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(app.TokenSecret, cancellationToken),
            await settings.GetAsync<CalendarWindowSettings>(CalendarWindowSettings.Section, cancellationToken)), cancellationToken);
    }

    /// <summary>The request's snapshot, read inside the gate by <c>MissingSettingAsync</c>, so the card loads what was checked.</summary>
    public static Task<KeyedSaved> ReadSavedAsync(HomepageWidgetContext context, KeyedCalendarApp app) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, app, context.Aborted));

    /// <summary>Organizr's not_empty check: the URL, then the API key.</summary>
    public static string? MissingSetting(KeyedCalendarApp app, ServerListSettings settings, string? token) =>
        !ArrSettings.HasAny(settings.Url) ? app.UrlKey
        : !ArrSettings.HasAny(token) ? app.TokenKey
        : null;

    /// <summary>The servers to call: each URL of the first places of the list, with the key in the same place of the key list.</summary>
    public static IReadOnlyList<ArrServer> Servers(ServerListSettings settings, string? token)
    {
        var tokens = ArrSettings.Positions(token);
        return [.. ArrSettings.Positions(settings.Url).Take(ArrSource.MaxServers)
            .Select((url, index) => (Url: url, Index: index))
            .Where(place => place.Url.Length > 0)
            .Select(place => new ArrServer(
                place.Index,
                IntegrationServer.Create(place.Url, settings.DisableCertCheck, settings.UseCustomCertificate),
                place.Index < tokens.Count && tokens[place.Index].Length > 0 ? tokens[place.Index] : null))];
    }

    /// <summary>The events of the window from every server, sorted, at most <see cref="ArrSource.MaxEvents"/> nearest today.</summary>
    public static async Task<(CalendarWindow Window, ArrResult<CalendarEvent> Result)> CalendarAsync(
        IServiceProvider services, KeyedCalendarApp app, KeyedSaved saved, CancellationToken cancellationToken)
    {
        var time = services.GetRequiredService<TimeProvider>();
        var window = CalendarWindow.For(time.GetUtcNow(), time.LocalTimeZone, saved.Window.PastDays, saved.Window.FutureDays);
        var servers = Servers(saved.Settings, saved.Token);
        var key = $"{Key(saved.Settings, saved.Token)}|{window.First}|{window.Last}|{window.Zone.Id}";
        var result = await services.GetRequiredService<ArrFeed>().GetAsync($"{app.Id}.calendar", key, token => ReadAsync(
            services, app, servers, app.ReadCalendarAsync, (index, body) => app.Events(index, body).Where(window.Contains), token), cancellationToken);
        return (window, result with { Items = ArrSource.NearestToToday(result.Items, window, ArrSource.MaxEvents) });
    }

    /// <summary>The <see cref="CalendarFeed"/> of <paramref name="app"/>, for a merged calendar.</summary>
    public static CalendarFeed Feed(KeyedCalendarApp app) => new(app.Id, app.Name, async context =>
        (await CalendarAsync(context.Services, app, await ReadSavedAsync(context, app), context.Aborted)).Result);

    /// <summary>A connection test of <paramref name="settings"/> (saved or not): one uncached call to every server.</summary>
    public static Task<ArrResult<JsonElement>> TestAsync(
        IServiceProvider services, KeyedCalendarApp app, ServerListSettings settings, string? token, CancellationToken cancellationToken) =>
        ReadAsync<JsonElement>(services, app, Servers(settings, token), app.TestAsync, (_, _) => [], cancellationToken);

    /// <summary>Calls every server at once and keeps what each gave; nothing is thrown and only exception types are logged.</summary>
    private static async Task<ArrResult<T>> ReadAsync<T>(
        IServiceProvider services, KeyedCalendarApp app, IReadOnlyList<ArrServer> servers,
        Func<IntegrationClients, IntegrationServer, string, CancellationToken, Task<JsonAnswer>> call,
        Func<int, JsonElement, IEnumerable<T>> read, CancellationToken cancellationToken)
    {
        // Taken before the first wait: a shared read can outlive the request that started it.
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(KeyedCalendarSource));
        var results = await Task.WhenAll(servers.Select(server => OneAsync(clients, server, app, call, read, logger, cancellationToken)));
        return new ArrResult<T>([.. results.Select(r => r.Outcome)], [.. results.SelectMany(r => r.Items)], null, [.. servers.Select(s => s.Index)]);
    }

    private static async Task<(ArrOutcome Outcome, IReadOnlyList<T> Items)> OneAsync<T>(
        IntegrationClients clients, ArrServer server, KeyedCalendarApp app,
        Func<IntegrationClients, IntegrationServer, string, CancellationToken, Task<JsonAnswer>> call,
        Func<int, JsonElement, IEnumerable<T>> read, ILogger logger, CancellationToken cancellationToken)
    {
        if (server.Server is null)
        {
            return (ArrOutcome.Unreachable, []);
        }

        if (string.IsNullOrEmpty(server.Token))
        {
            return (ArrOutcome.NotConfigured, []);
        }

        if (!app.IsUsableKey(server.Token))
        {
            return (ArrOutcome.Rejected, []);
        }

        try
        {
            var answer = await call(clients, server.Server, server.Token, cancellationToken);
            if (answer.IsRejected)
            {
                LogRefused(logger, app.Name, server.Index + 1);
                return (ArrOutcome.Rejected, []);
            }

            if (answer.Body is not { } body)
            {
                LogBadAnswer(logger, app.Name, server.Index + 1, (int)answer.Status);
                return (ArrOutcome.BadAnswer, []);
            }

            return (ArrOutcome.Ok, read(server.Index, body).ToList());
        }
        catch (Exception exception)
        {
            // The text can carry the URL, and with it the key these apps take in the path; the type says enough.
            LogFailed(logger, app.Name, server.Index + 1, exception.GetType().Name);
            return (exception is HttpRequestException or OperationCanceledException or IOException ? ArrOutcome.Unreachable : ArrOutcome.BadAnswer, []);
        }
    }

    /// <summary>The servers, certificate checks and key list, for the cache key; the keys only as a hash.</summary>
    private static string Key(ServerListSettings settings, string? token)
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
