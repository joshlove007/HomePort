using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;

namespace HomePort.Web.Https;

/// <summary>
/// Every open connection to HomePort, on each of its ports. Closing a port or an address only stops new connections, so
/// those that are open there are ended too: a WebSocket or a busy browser would stay on it for days. And a change to https is
/// only confirmed over a connection made after it, since an older one says nothing about whether anyone can still get in. So
/// the older ones elsewhere close as soon as they're idle, and never in the middle of a page, an upload or a WebSocket.
/// </summary>
internal sealed class OpenConnections
{
    private readonly ConcurrentDictionary<Connection, bool> _open = new();
    private readonly TaskCompletionSource _leave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Doors _doors = new(_ => false);

    // Which ports are closed. Another one for each change to https.
    private sealed record Doors(Func<EndPoint?, bool> IsClosed);

    /// <param name="doors">As they were when it was made.</param>
    private sealed class Connection(ConnectionContext context, Doors doors)
    {
        private readonly Lock _lock = new();
        private int _requests;
        private bool _isHttp2;
        private bool _old;

        public EndPoint? Local { get; } = context.LocalEndPoint;

        public Doors Doors { get; } = doors;

        public void End(string why) => context.Abort(new ConnectionAbortedException(why));

        public void Begin(bool isHttp2)
        {
            lock (_lock)
            {
                _isHttp2 = isHttp2;
                _requests++;
            }
        }

        public void Done()
        {
            lock (_lock)
            {
                _requests--;
                CloseIdle();
            }
        }

        public void Retire()
        {
            lock (_lock)
            {
                _old = true;
                CloseIdle();
            }
        }

        // HTTP/2 lets the requests under way finish and only stops new ones. HTTP/1.1 would break off what is being read.
        private void CloseIdle()
        {
            if (_old && (_requests == 0 || _isHttp2))
            {
                context.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
            }
        }
    }

    public async Task RunAsync(ConnectionContext context, ConnectionDelegate next)
    {
        // Noted before the look at whether it's closed, so a change in between is seen by one of the two.
        var connection = new Connection(context, _doors);
        _open[connection] = true;
        try
        {
            if (_doors.IsClosed(connection.Local))
            {
                context.Abort();
                return;
            }

            context.Features.Set(connection);
            var serving = next(context);
            if (await Task.WhenAny(serving, _leave.Task) == serving)
            {
                await serving;
            }
        }
        finally
        {
            _open.TryRemove(connection, out _);
        }
    }

    /// <summary>First in the pipeline: keeps track of the requests on each connection.</summary>
    public Task TrackAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Features.Get<Connection>() is { } connection)
        {
            var isHttp2 = HttpProtocol.IsHttp2(http.Request.Protocol);
            connection.Begin(isHttp2);
            http.Response.OnCompleted(() =>
            {
                connection.Done();
                return Task.CompletedTask;
            });
            if (!isHttp2)
            {
                http.Response.OnStarting(() =>
                {
                    // The browser has to know with the answer, or it sends the next request the same way.
                    if (!IsNew(http) && http.Response.StatusCode != StatusCodes.Status101SwitchingProtocols)
                    {
                        http.Response.Headers.Connection = "close";
                    }

                    return Task.CompletedTask;
                });
            }
        }

        return next(http);
    }

    /// <summary>
    /// The settings for https changed. Ends the connections on a port or an address that's closed now, and the others once
    /// they're idle: a browser keeps several, and would send the confirmation over one of those.
    /// </summary>
    public void Change(Func<EndPoint?, bool> isClosed)
    {
        _doors = new Doors(isClosed);
        foreach (var connection in _open.Keys)
        {
            if (isClosed(connection.Local))
            {
                connection.End("HomePort doesn't answer here any more.");
            }
            else
            {
                connection.Retire();
            }
        }
    }

    /// <summary>HomePort is stopping (<see cref="Hosting.QuickStop"/>): cuts every connection that's still open. Returns how many.</summary>
    public int EndAll()
    {
        var open = _open.Keys.ToList();
        open.ForEach(connection => connection.End("HomePort is stopping."));
        return open.Count;
    }

    /// <summary>HomePort is stopping: doesn't wait any longer for requests that go on without their connection.</summary>
    public void Leave() => _leave.TrySetResult();

    /// <summary>Whether a request came over a connection made after the latest change, where HomePort still answers.</summary>
    public bool IsNew(HttpContext http) =>
        http.Features.Get<Connection>() is not { } connection || (ReferenceEquals(connection.Doors, _doors) && !connection.Doors.IsClosed(connection.Local));
}
