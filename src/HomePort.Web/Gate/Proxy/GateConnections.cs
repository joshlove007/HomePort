using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The requests the gate is passing on right now. New requests are checked when they arrive; this closes the ones already
/// open that their person couldn't open any more (docs/gate.md "When access ends"): signed out, screen locked, a session or account
/// ended, a stricter rule, the app off or in maintenance. It looks again within <see cref="Tick"/> of a change HomePort
/// knows about, and every <see cref="Interval"/> for the rest (a session that expired, a change by the admin command).
/// One query reads every session behind them, however many connections each has.
/// </summary>
internal sealed partial class GateConnections(
    GateConfig config, HomePortOptions options, IServiceScopeFactory scopes, TimeProvider time, ILogger<GateConnections> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>When the sessions couldn't be read: how long until the next try. Nobody is cut off meanwhile.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(5);

    /// <summary>An ordinary request this young gets to finish, so a change doesn't break a page that is just loading or saving.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<GateConnection, bool> _open = new();
    private bool _unreadable;

    public int Count => _open.Count;

    /// <summary>Follows a request the gate let through, until the result is disposed.</summary>
    public GateConnection Open(HttpContext http, GateRoute route, ForwardAuthIdentity caller)
    {
        var connection = new GateConnection(http, route, caller.SessionId, time.GetUtcNow(), closed => _open.TryRemove(closed, out _));
        _open[connection] = true;
        return connection;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, time);
        (long Access, object? Rules) seen = (-1, null);
        var due = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // Taken before looking, so a change made meanwhile is looked at on the next tick.
            var current = (AccessGeneration.Current, config.CurrentRules);
            if (_open.IsEmpty || (current == seen && time.GetUtcNow() < due))
            {
                continue;
            }

            try
            {
                due = time.GetUtcNow() + await CheckAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // A failed round must never stop the host or cut anyone off; the next one tries again.
                LogFailed(logger, e.GetType().Name);
                due = time.GetUtcNow() + Retry;
            }

            seen = current;
        }
    }

    /// <summary>Closes what its person couldn't open any more; returns how long the rest can wait for the next look.</summary>
    internal async Task<TimeSpan> CheckAsync(CancellationToken cancellationToken)
    {
        var connections = _open.Keys.ToList();
        var sessions = await ReadSessionsAsync(connections, cancellationToken);

        var routes = config.Routes.ToDictionary(route => route.Id);
        var trusted = options.GetTrustedProxyNetworks();
        var next = sessions is null ? Retry : Interval;
        var closed = new Dictionary<(string App, GateEnd Why), int>();
        foreach (var connection in connections)
        {
            if (End(connection, routes.GetValueOrDefault(connection.Route.Id), trusted, sessions) is not { } why)
            {
                continue;
            }

            if (!connection.IsWebSocket && time.GetUtcNow() - connection.Opened < Grace)
            {
                next = next < Grace ? next : Grace;
                continue;
            }

            if (connection.Close(why))
            {
                var key = (connection.Route.PathPrefix ?? connection.Route.Host, why);
                closed[key] = closed.GetValueOrDefault(key) + 1;
            }
        }

        foreach (var ((app, why), count) in closed)
        {
            LogClosed(logger, count, app, why);
        }

        return next;
    }

    /// <summary>
    /// The active sessions behind <paramref name="connections"/>, or null when they can't be read. Then whoever is signed
    /// in keeps what's open, until a later look works: a database that's busy or broken must not cut everyone off.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, Sessions.ActiveSession>?> ReadSessionsAsync(IReadOnlyList<GateConnection> connections, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ReadTimeout);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            // The admin command changes the gate from another process.
            await config.CheckExternalAsync(scope.ServiceProvider, limit.Token);
            var ids = connections.Select(connection => connection.SessionId).OfType<string>().Distinct().ToList();
            var sessions = await Sessions.FindActiveAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), ids, time.GetUtcNow().UtcDateTime, limit.Token);
            _unreadable = false;
            return sessions;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            if (!_unreadable)
            {
                LogUnreadable(logger, e.GetType().Name);
            }

            _unreadable = true;
            return null;
        }
    }

    /// <summary>
    /// Why the gate wouldn't let this request in now, or null when it would, with the same rules as
    /// <see cref="GateMiddleware.DecideAsync"/>. Someone who needed no sign-in is judged by the rules alone.
    /// </summary>
    private static GateEnd? End(
        GateConnection connection, GateRoute? route, IReadOnlyList<IPNetwork> trusted, IReadOnlyDictionary<string, Sessions.ActiveSession>? sessions)
    {
        if (route is null || route.Host != connection.Route.Host || route.PathPrefix != connection.Route.PathPrefix || route.Maintenance)
        {
            return GateEnd.AppUnavailable;
        }

        var access = GatePathRules.Access(route, route.AppPath(connection.Path));
        var lan = GateRules.IsLan(connection.Client, route.LanNetworks, trusted);
        if (access.Refuses(lan))
        {
            return GateEnd.NoAccess;
        }

        if (!access.NeedsSignIn(lan))
        {
            return null;
        }

        if (connection.SessionId is not { } sessionId)
        {
            return GateEnd.NoAccess;
        }

        return sessions is null || (sessions.TryGetValue(sessionId, out var active) &&
                                    GateRules.IsAllowed(route, new ForwardAuthIdentity(active.UserId, active.Username, null, active.GroupId, null), access))
            ? null
            : GateEnd.NoAccess;
    }

    [LoggerMessage(EventId = 927, Level = LogLevel.Information, Message = "Closed {Count} open connections to {App}: {Why}")]
    private static partial void LogClosed(ILogger logger, int count, string app, GateEnd why);

    [LoggerMessage(EventId = 928, Level = LogLevel.Warning, Message =
        "Couldn't read the sessions behind the gate's open connections ({Error}); they stay open until it works again")]
    private static partial void LogUnreadable(ILogger logger, string error);

    [LoggerMessage(EventId = 929, Level = LogLevel.Warning, Message = "Checking the gate's open connections failed ({Error}); trying again")]
    private static partial void LogFailed(ILogger logger, string error);
}

/// <summary>Why the gate closes an open connection.</summary>
internal enum GateEnd
{
    /// <summary>Signed out, or no longer allowed.</summary>
    NoAccess,

    /// <summary>The app was turned off, removed or moved, or is in maintenance.</summary>
    AppUnavailable,
}

/// <summary>
/// One request the gate is passing on. The request's <see cref="HttpContext"/> is used again once it's done, so nothing
/// here touches it after <see cref="Dispose"/>.
/// </summary>
internal sealed class GateConnection : IDisposable
{
    /// <summary>How long a WebSocket gets to say goodbye before its connection is cut.</summary>
    private static readonly TimeSpan Goodbye = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private readonly HttpContext _http;
    private readonly Action<GateConnection> _done;
    private GateSocketStream? _socket;
    private bool _closing;
    private bool _finished;

    public GateConnection(HttpContext http, GateRoute route, string? sessionId, DateTimeOffset opened, Action<GateConnection> done)
    {
        (_http, _done, Route, SessionId, Opened) = (http, done, route, sessionId, opened);
        (Path, Client) = (http.Request.Path, GateRules.ClientAddress(http));
        GateSocketStream.Follow(http, socket =>
        {
            lock (_lock)
            {
                _socket = socket;
            }
        });
    }

    /// <summary>The app as it was when the request came in.</summary>
    public GateRoute Route { get; }

    public PathString Path { get; }

    /// <summary>The address the LAN rules go by (<see cref="GateRules.ClientAddress"/>).</summary>
    public IPAddress? Client { get; }

    /// <summary>The HomePort session behind it, or null for someone who isn't signed in.</summary>
    public string? SessionId { get; }

    public DateTimeOffset Opened { get; }

    public bool IsWebSocket
    {
        get
        {
            lock (_lock)
            {
                return _socket is not null;
            }
        }
    }

    /// <summary>Ends it: a WebSocket with a close code, anything else by cutting the connection. False when it's over or ending already.</summary>
    public bool Close(GateEnd why)
    {
        GateSocketStream socket;
        lock (_lock)
        {
            if (_closing || _finished)
            {
                return false;
            }

            _closing = true;
            if (_socket is null)
            {
                _http.Abort();
                return true;
            }

            socket = _socket;
        }

        _ = CloseSocketAsync(socket, why);
        return true;
    }

    private async Task CloseSocketAsync(GateSocketStream socket, GateEnd why)
    {
        using var limit = new CancellationTokenSource(Goodbye);
        try
        {
            var (code, reason) = why == GateEnd.AppUnavailable
                ? (WebSocketCloseStatus.EndpointUnavailable, "The app is off or in maintenance")
                : (WebSocketCloseStatus.PolicyViolation, "Signed out or no longer allowed");
            await socket.CloseAsync(code, reason, limit.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // It ended by itself, or the browser isn't reading: cut below.
        }

        // The browser's answer goes on to the app, which then closes its side; that ends the request.
        await Task.Delay(Timeout.InfiniteTimeSpan, limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_lock)
        {
            if (!_finished)
            {
                _http.Abort();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _finished = true;
        }

        _done(this);
    }
}
