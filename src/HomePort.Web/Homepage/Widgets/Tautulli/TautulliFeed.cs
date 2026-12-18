using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Tautulli;

namespace HomePort.Web.Homepage.Widgets.Tautulli;

internal enum TautulliOutcome
{
    Ok,

    /// <summary>Tautulli answered, but not with a usable result (refused key, error result, unreadable or odd body).</summary>
    BadAnswer,

    /// <summary>No answer at all (connection, TLS, timeout).</summary>
    Unreachable,
}

/// <summary>One fetch of the home stats (a list of stats) and the libraries table (a list of library rows).</summary>
internal sealed record TautulliStats(TautulliOutcome Outcome, JsonElement? HomeStats, JsonElement? Libraries);

/// <summary>A configured Tautulli: where it is and its API key (the first of Organizr's comma separated keys).</summary>
internal sealed record TautulliConnection(TautulliSettings Settings, IntegrationServer Server, string ApiKey)
{
    /// <summary>The name the widget's HTTP clients are registered under.</summary>
    public const string ClientName = "tautulli";

    /// <summary>The saved settings and API key, read as one snapshot that has ended when this returns.</summary>
    public static Task<(TautulliSettings Settings, string? ApiKey)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<TautulliSettings>(TautulliSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(TautulliSettings.ApiKeySecret, cancellationToken)
        ), cancellationToken);

    /// <summary>The connection, or null when the URL or the key is missing.</summary>
    public static TautulliConnection? From(TautulliSettings settings, string? apiKey) =>
        settings.Server() is { } server && TautulliSettings.First(apiKey) is { Length: > 0 } key ? new TautulliConnection(settings, server, key) : null;

    /// <summary>The saved connection, or null when it isn't set up.</summary>
    public static async Task<TautulliConnection?> OpenSavedAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var (settings, apiKey) = await ReadSavedAsync(services, cancellationToken);
        return From(settings, apiKey);
    }

    /// <summary>
    /// The saved connection for a route that passed the gate: the item and the saved settings and key are read as one
    /// snapshot and the gate is checked again on it (<see cref="HomepageGateSnapshot"/>), so Tautulli is only ever asked
    /// with settings the caller passed the gate with, and the blocks shown are the ones those settings allow.
    /// </summary>
    public static async Task<(TautulliConnection? Connection, HomepageGateFailure? Failure)> OpenGatedAsync(HomepageWidgetContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.Services;
        var (saved, failure) = await HomepageGateSnapshot.ReadAsync(context, async () =>
        (
            Settings: await services.GetRequiredService<SettingsStore>().GetAsync<TautulliSettings>(TautulliSettings.Section, context.Aborted),
            ApiKey: await services.GetRequiredService<SecretStore>().GetAsync(TautulliSettings.ApiKeySecret, context.Aborted)
        ), s => TautulliWidget.MissingSetting(s.Settings, s.ApiKey));
        return failure is null ? (From(saved.Settings, saved.ApiKey), null) : (null, failure);
    }

    public TautulliClient Client(IServiceProvider services) =>
        services.GetRequiredService<IntegrationClients>().Create<TautulliClient>(ClientName, Server);

    /// <summary>
    /// What cached answers are kept under: the address, the certificate options and a hash of the key, so changing any
    /// of them never serves the old connection's answer.
    /// </summary>
    public string CacheKey =>
        $"{Server.BaseUri}|{Server.DisableCertCheck}|{Server.UseCustomCertificate}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ApiKey)))[..16]}";
}

/// <summary>
/// Fetches Tautulli's stats and user names for every viewer of the card and the compat routes. Answers are shared for a
/// while (failures for less) and only one fetch of each runs at a time, so however many people (or cross-site pages)
/// ask, Tautulli gets at most one round of stats calls a minute (one per stat and the libraries table) and one names
/// call every ten minutes. A fetch belongs to no viewer: it runs with its own timeout, so the viewer who happened to
/// start it leaving doesn't cancel it.
/// </summary>
internal sealed partial class TautulliFeed(TimeProvider time, ILogger<TautulliFeed> logger) : IDisposable
{
    public static readonly TimeSpan StatsFor = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan NamesFor = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan FailureFor = TimeSpan.FromSeconds(15);

    /// <summary>Names are a nice-to-have for the Plex card: after a failure, it shows Plex's own names for a minute.</summary>
    public static readonly TimeSpan NamesFailureFor = TimeSpan.FromMinutes(1);

    /// <summary>Most users kept in the name map; names are cut to <see cref="MaxNameLength"/>.</summary>
    public const int MaxUsers = 5000;

    public const int MaxNameLength = 200;

    /// <summary>How long one shared fetch may take, the body included, before it counts as unreachable.</summary>
    internal TimeSpan FetchTimeout { get; init; } = IntegrationHttp.DefaultTimeout;

    /// <summary>
    /// How long a Plex request waits for names (<see cref="TautulliNames"/>) before it shows Plex's own; the fetch goes
    /// on and is cached. Settable so tests don't depend on how fast a loaded machine is.
    /// </summary>
    internal TimeSpan NamesWait { get; set; } = TimeSpan.FromSeconds(3);

    private readonly Shared<TautulliStats> _stats = new();
    private readonly Shared<IReadOnlyDictionary<string, string>?> _names = new();

    /// <summary>The stats, cached or fetched.</summary>
    public Task<TautulliStats> GetStatsAsync(IServiceProvider services, TautulliConnection connection, CancellationToken cancellationToken) =>
        GetAsync(_stats, connection.CacheKey, token => LoadStatsAsync(services, connection, token),
            stats => stats.Outcome == TautulliOutcome.Ok ? StatsFor : FailureFor, cancellationToken);

    /// <summary>Plex user name to Tautulli friendly name; null when Tautulli couldn't say.</summary>
    public Task<IReadOnlyDictionary<string, string>?> GetNamesAsync(IServiceProvider services, TautulliConnection connection, CancellationToken cancellationToken) =>
        GetAsync(_names, connection.CacheKey, token => LoadNamesAsync(services, connection, token),
            names => names is null ? NamesFailureFor : NamesFor, cancellationToken);

    /// <summary>
    /// One uncached fetch, for the shared cache and the connection tests: each stat the card knows, asked for by id
    /// (so HomePort's switches don't depend on which cards Tautulli's own dashboard shows), and the libraries table,
    /// all at once. The stats are combined into one list; any unusable answer makes the whole fetch a bad answer.
    /// </summary>
    public static async Task<TautulliStats> FetchStatsAsync(IServiceProvider services, TautulliConnection connection, CancellationToken cancellationToken)
    {
        var client = connection.Client(services);
        var stats = TautulliRows.Stats.Select(stat => client.GetHomeStatAsync(connection.ApiKey, stat.Id, cancellationToken)).ToList();
        var libraries = client.GetLibrariesTableAsync(connection.ApiKey, cancellationToken);
        await Task.WhenAll([.. stats, libraries]);
        var combined = new List<JsonElement>();
        for (var index = 0; index < stats.Count; index++)
        {
            if (StatOf(stats[index].Result.Data, TautulliRows.Stats[index].Id) is not { } found)
            {
                return new TautulliStats(TautulliOutcome.BadAnswer, null, null);
            }

            combined.AddRange(found);
        }

        var rows = libraries.Result.Data is { ValueKind: JsonValueKind.Object } table &&
                   table.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data
            : (JsonElement?)null;
        return rows is null
            ? new TautulliStats(TautulliOutcome.BadAnswer, null, null)
            : new TautulliStats(TautulliOutcome.Ok, JsonSerializer.SerializeToElement(combined), rows);
    }

    /// <summary>
    /// What one <c>get_home_stats</c> call with <c>stat_id</c> gave for <paramref name="statId"/>: the stat object; from
    /// a list (an empty one when there's no such stat, all stats from a Tautulli that ignores the id) the ones with
    /// that id. Null when the answer is anything else, including a stat with another id.
    /// </summary>
    internal static IReadOnlyList<JsonElement>? StatOf(JsonElement? data, string statId) => data switch
    {
        { ValueKind: JsonValueKind.Object } stat => TautulliRows.Text(stat, "stat_id", 100) == statId ? [stat] : null,
        { ValueKind: JsonValueKind.Array } list => [.. list.EnumerateArray()
            .Where(stat => stat.ValueKind == JsonValueKind.Object && TautulliRows.Text(stat, "stat_id", 100) == statId).Take(1)],
        _ => null,
    };

    public void Dispose()
    {
        _stats.Dispose();
        _names.Dispose();
    }

    private async Task<T> GetAsync<T>(Shared<T> shared, string key, Func<CancellationToken, Task<T>> fetch, Func<T, TimeSpan> lifetime, CancellationToken cancellationToken)
    {
        if (shared.Cached(key, time.GetUtcNow()) is { } hit)
        {
            return hit.Value;
        }

        await shared.Fetch.WaitAsync(cancellationToken);
        if (shared.Cached(key, time.GetUtcNow()) is { } fresh)
        {
            shared.Fetch.Release();
            return fresh.Value;
        }

        // The fetch releases the lock when it ends, not when this caller stops waiting, so there's still only one at a time.
        return await FetchAndCacheAsync(shared, key, fetch, lifetime).WaitAsync(cancellationToken);
    }

    private async Task<T> FetchAndCacheAsync<T>(Shared<T> shared, string key, Func<CancellationToken, Task<T>> fetch, Func<T, TimeSpan> lifetime)
    {
        try
        {
            using var timeout = new CancellationTokenSource(FetchTimeout);
            var value = await fetch(timeout.Token);
            shared.Store(key, time.GetUtcNow() + lifetime(value), value);
            return value;
        }
        finally
        {
            shared.Fetch.Release();
        }
    }

    private async Task<TautulliStats> LoadStatsAsync(IServiceProvider services, TautulliConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var stats = await FetchStatsAsync(services, connection, cancellationToken);
            if (stats.Outcome != TautulliOutcome.Ok)
            {
                LogBadAnswer(logger, "stats");
            }

            return stats;
        }
        catch (Exception exception)
        {
            // Cancelled can only mean timed out here, never a viewer leaving. Anything else that isn't a transport
            // failure came from reading the answer. The message can carry the URL; the type says enough.
            LogFailed(logger, "stats", exception.GetType().Name);
            return new TautulliStats(IsTransport(exception) ? TautulliOutcome.Unreachable : TautulliOutcome.BadAnswer, null, null);
        }
    }

    internal static bool IsTransport(Exception exception) => exception is HttpRequestException or IOException or OperationCanceledException;

    private async Task<IReadOnlyDictionary<string, string>?> LoadNamesAsync(IServiceProvider services, TautulliConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await connection.Client(services).GetUsersAsync(connection.ApiKey, cancellationToken);
            if (reply.Data is not { ValueKind: JsonValueKind.Array } users)
            {
                LogBadAnswer(logger, "users");
                return null;
            }

            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var user in users.EnumerateArray().Where(user => user.ValueKind == JsonValueKind.Object).Take(MaxUsers))
            {
                if (TautulliRows.Text(user, "username", MaxNameLength) is { Length: > 0 } username &&
                    TautulliRows.Text(user, "friendly_name", MaxNameLength) is { Length: > 0 } friendly)
                {
                    names[username] = friendly;
                }
            }

            return names;
        }
        catch (Exception exception)
        {
            LogFailed(logger, "users", exception.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tautulli answered without usable {What}.")]
    private static partial void LogBadAnswer(ILogger logger, string what);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tautulli's {What} couldn't be loaded ({Error}).")]
    private static partial void LogFailed(ILogger logger, string what, string error);

    /// <summary>One shared answer: the lock that lets one fetch run, and the last answer with its key and expiry.</summary>
    private sealed class Shared<T> : IDisposable
    {
        private readonly Lock _lock = new();
        private (string Key, DateTimeOffset Until, T Value)? _cached;

        public SemaphoreSlim Fetch { get; } = new(1, 1);

        public Hit? Cached(string key, DateTimeOffset now)
        {
            lock (_lock)
            {
                return _cached is { } cached && cached.Key == key && now < cached.Until ? new Hit(cached.Value) : null;
            }
        }

        public void Store(string key, DateTimeOffset until, T value)
        {
            lock (_lock)
            {
                _cached = (key, until, value);
            }
        }

        public void Dispose() => Fetch.Dispose();

        public sealed record Hit(T Value);
    }
}
