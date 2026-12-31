using System.Collections.Concurrent;

namespace HomePort.Web.Gate.Proxy;

/// <summary>What the last health check saw of an app's backend, with the framing headers of its answer when it was up.</summary>
internal sealed record GateBackendStatus(bool Up, int? StatusCode, string? Problem, DateTimeOffset Checked, GateFramingHeaders? Framing = null);

/// <summary>
/// Checks every enabled backend once a minute (an HTTP GET of the backend URL, 5 seconds at most, a few at a time) so the
/// admin page can show which apps are reachable. Any HTTP answer counts as up; only connection failures and timeouts
/// are down. Only admin-configured URLs are ever called.
/// </summary>
internal sealed partial class GateHealth(GateConfig config, IHttpClientFactory clients, TimeProvider time, ILogger<GateHealth> logger) : BackgroundService
{
    public const string Client = "homeport-gate-health";
    public const string UnverifiedClient = "homeport-gate-health-unverified";
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>The <see cref="GateBackendStatus.Problem"/> of a backend that didn't answer within <see cref="Timeout"/>.</summary>
    public const string TimedOut = "timed out";

    private readonly ConcurrentDictionary<int, GateBackendStatus> _status = new();

    public GateBackendStatus? Status(int appId) =>
        config.Refusal(appId) is { } reason ? new GateBackendStatus(false, null, reason, time.GetUtcNow()) : _status.GetValueOrDefault(appId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await CheckAllAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // A failed round must never stop the host; the next one tries again.
                LogRoundFailed(logger, e.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Checks every gated app now (also after an admin saves), at most four at a time.</summary>
    public async Task CheckAllAsync(CancellationToken cancellationToken)
    {
        var routes = config.HealthRoutes;
        foreach (var id in _status.Keys.Where(id => routes.All(route => route.Id != id)))
        {
            _status.TryRemove(id, out _);
        }

        await Parallel.ForEachAsync(routes, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (route, ct) => _status[route.Id] = await CheckAsync(route, ct));
    }

    private async Task<GateBackendStatus> CheckAsync(GateRoute route, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var client = clients.CreateClient(route.AcceptAnyCertificate ? UnverifiedClient : Client);
            using var request = Request(route);
            // Headers are enough; disposing the response drops the body unread.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return new GateBackendStatus(true, (int)response.StatusCode, null, time.GetUtcNow(), new GateFramingHeaders(
                Values(response, Microsoft.Net.Http.Headers.HeaderNames.XFrameOptions), Values(response, Microsoft.Net.Http.Headers.HeaderNames.ContentSecurityPolicy)));
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var problem = e is OperationCanceledException ? TimedOut : "unreachable";
            LogDown(logger, route.Host, problem);
            return new GateBackendStatus(false, null, problem, time.GetUtcNow());
        }
    }

    /// <summary>
    /// The check's GET of the backend, with the same <c>Host</c> live requests carry (the public host name when
    /// <see cref="GateRoute.PreserveHost"/> is on), so the framing headers it notes are the ones people get.
    /// </summary>
    internal static HttpRequestMessage Request(GateRoute route)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, route.Backend);
        request.Options.Set(BackendConnect.AllowLocal, route.AllowLocalBackend);
        if (route.PreserveHost)
        {
            request.Headers.Host = route.Host;
        }

        return request;
    }

    // A few fields at most: it's only shown on the admin page.
    private static string[] Values(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? [.. values.Take(8)] : [];

    [LoggerMessage(EventId = 920, Level = LogLevel.Debug, Message = "Gate backend for {Host} is down ({Problem})")]
    private static partial void LogDown(ILogger logger, string host, string problem);

    [LoggerMessage(EventId = 921, Level = LogLevel.Warning, Message = "Gate health round failed ({ExceptionType})")]
    private static partial void LogRoundFailed(ILogger logger, string exceptionType);
}
