using System.Text.Json;
using HomePort.Integrations;
using HomePort.Integrations.Speedtest;

namespace HomePort.Web.Homepage.Widgets.Speedtest;

internal enum SpeedtestOutcome
{
    Ok,

    /// <summary>Speedtest-Tracker answered, but not with a 2xx JSON object.</summary>
    BadAnswer,

    /// <summary>No answer at all (connection, TLS, timeout).</summary>
    Unreachable,
}

/// <summary>One fetch of the latest result, and the results seen so far for the chart (oldest first).</summary>
internal sealed record SpeedtestReading(SpeedtestOutcome Outcome, JsonElement? Body, IReadOnlyList<SpeedtestPoint> History);

/// <summary>A test as drawn on the chart: Mbit/s down and up.</summary>
internal sealed record SpeedtestPoint(string Id, double Download, double Upload);

/// <summary>
/// Fetches Speedtest-Tracker's latest result for every viewer of the card and the compat route. Results are shared for
/// <see cref="CacheFor"/> (failures for <see cref="FailureCacheFor"/>) and only one fetch runs at a time, so however
/// many people (or cross-site pages) ask, the app gets at most one call a minute. The fetch belongs to no viewer: it
/// runs with its own <see cref="FetchTimeout"/>, so the viewer who happened to start it leaving doesn't cancel it for
/// everyone else, and each viewer stops waiting on their own. The tracker's public endpoint only
/// has the latest test, so the chart's history is the distinct results seen since HomePort started, at most
/// <see cref="MaxHistory"/>, and starts over when the URL changes.
/// </summary>
internal sealed partial class SpeedtestFeed(TimeProvider time, ILogger<SpeedtestFeed> logger) : IDisposable
{
    public const string ClientName = "speedtest";

    public const int MaxHistory = 48;

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>How long one shared fetch may take, the body included, before it counts as unreachable.</summary>
    internal TimeSpan FetchTimeout { get; init; } = IntegrationHttp.DefaultTimeout;

    private readonly SemaphoreSlim _fetch = new(1, 1);
    private readonly Lock _lock = new();
    private readonly List<SpeedtestPoint> _history = [];
    private string? _historyKey;
    private (string Key, DateTimeOffset Until, SpeedtestReading Reading)? _cached;

    public async Task<SpeedtestReading> GetAsync(IntegrationClients clients, IntegrationServer server, CancellationToken cancellationToken)
    {
        var key = KeyOf(server);
        if (Cached(key) is { } hit)
        {
            return hit;
        }

        await _fetch.WaitAsync(cancellationToken);
        if (Cached(key) is { } fresh)
        {
            _fetch.Release();
            return fresh;
        }

        // FetchAndCacheAsync releases _fetch when the fetch ends, not when this caller stops waiting for it, so there's
        // still only one fetch at a time.
        return await FetchAndCacheAsync(clients, server, key).WaitAsync(cancellationToken);
    }

    private async Task<SpeedtestReading> FetchAndCacheAsync(IntegrationClients clients, IntegrationServer server, string key)
    {
        try
        {
            using var timeout = new CancellationTokenSource(FetchTimeout);
            var reading = await FetchAsync(clients, server, key, timeout.Token);
            lock (_lock)
            {
                _cached = (key, time.GetUtcNow() + (reading.Outcome == SpeedtestOutcome.Ok ? CacheFor : FailureCacheFor), reading);
            }

            return reading;
        }
        finally
        {
            _fetch.Release();
        }
    }

    /// <summary>One uncached call, for the settings page's test button. Throws when the app can't be reached.</summary>
    public static Task<SpeedtestAnswer> TestAsync(IntegrationClients clients, IntegrationServer server, CancellationToken cancellationToken) =>
        clients.Create<SpeedtestClient>(ClientName, server).GetLatestAsync(cancellationToken);

    /// <summary>
    /// The server for <paramref name="settings"/>, or null when the URL is empty or unusable. The timeout is the refresh
    /// interval, as the spec says, but at most 30 seconds so a slow app can't hold up every card for long.
    /// </summary>
    public static IntegrationServer? ServerFor(SpeedtestSettings settings) =>
        IntegrationServer.Create(settings.Url, settings.DisableCertCheck, settings.UseCustomCertificate,
            settings.RefreshMs > 0 ? TimeSpan.FromMilliseconds(Math.Min(settings.RefreshMs, 30_000)) : null);

    public void Dispose() => _fetch.Dispose();

    private async Task<SpeedtestReading> FetchAsync(IntegrationClients clients, IntegrationServer server, string key, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await TestAsync(clients, server, cancellationToken);
            if (answer.Body is not { } body)
            {
                LogBadAnswer(logger, (int)answer.Status);
                return new SpeedtestReading(SpeedtestOutcome.BadAnswer, null, Record(key, null));
            }

            return new SpeedtestReading(SpeedtestOutcome.Ok, body, Record(key, SpeedtestView.PointOf(body)));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            // Cancelled can only mean timed out here: HttpClient's timeout or the fetch's own, never a viewer leaving.
            // The message can carry the URL; the type says enough.
            LogUnreachable(logger, exception.GetType().Name);
            return new SpeedtestReading(SpeedtestOutcome.Unreachable, null, Record(key, null));
        }
    }

    private SpeedtestReading? Cached(string key)
    {
        lock (_lock)
        {
            return _cached is { } cached && cached.Key == key && time.GetUtcNow() < cached.Until ? cached.Reading : null;
        }
    }

    /// <summary>Adds a result to the history unless it's already there, and returns a copy of the history.</summary>
    private SpeedtestPoint[] Record(string key, SpeedtestPoint? point)
    {
        lock (_lock)
        {
            if (_historyKey != key)
            {
                _historyKey = key;
                _history.Clear();
            }

            if (point is not null && _history.TrueForAll(p => p.Id != point.Id))
            {
                _history.Add(point);
                if (_history.Count > MaxHistory)
                {
                    _history.RemoveAt(0);
                }
            }

            return [.. _history];
        }
    }

    private static string KeyOf(IntegrationServer server) => $"{server.BaseUri}|{server.DisableCertCheck}|{server.UseCustomCertificate}";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Speedtest-Tracker answered {Status} without a usable result.")]
    private static partial void LogBadAnswer(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Speedtest-Tracker couldn't be reached ({Error}).")]
    private static partial void LogUnreachable(ILogger logger, string error);
}
