using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;

namespace HomePort.Web.Https;

/// <summary>
/// Every open connection to HomePort, on each of its ports. Closing a port or an address only stops new connections, so
/// those that are open there are ended too: a WebSocket or a busy browser would stay on it for days. And a change to https is
/// only confirmed over a connection made after it: an older one says nothing about whether anyone can still get in.
/// </summary>
internal sealed class OpenConnections
{
    private readonly ConcurrentDictionary<Connection, bool> _open = new();
    private volatile Doors _doors = new(_ => false);

    // Which ports are closed. Another one for each change to https.
    private sealed record Doors(Func<EndPoint?, bool> IsClosed);

    /// <param name="Doors">As they were when it was made.</param>
    private sealed record Connection(ConnectionContext Context, EndPoint? Local, Doors Doors)
    {
        public bool Equals(Connection? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }

    public async Task RunAsync(ConnectionContext context, ConnectionDelegate next)
    {
        // Noted before the look at whether it's closed, so a change in between is seen by one of the two.
        var connection = new Connection(context, context.LocalEndPoint, _doors);
        _open[connection] = true;
        try
        {
            if (_doors.IsClosed(connection.Local))
            {
                context.Abort();
                return;
            }

            context.Features.Set(connection);
            await next(context);
        }
        finally
        {
            _open.TryRemove(connection, out _);
        }
    }

    /// <summary>
    /// The settings for https changed. Ends the connections on a port or an address that's closed now. The others close once
    /// they're idle: a browser keeps several, and would send the confirmation over one of those.
    /// </summary>
    public void Change(Func<EndPoint?, bool> isClosed)
    {
        _doors = new Doors(isClosed);
        foreach (var connection in _open.Keys)
        {
            if (isClosed(connection.Local))
            {
                connection.Context.Abort(new ConnectionAbortedException("HomePort doesn't answer here any more."));
            }
            else
            {
                connection.Context.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
            }
        }
    }

    /// <summary>Whether a request came over a connection made after the latest change, where HomePort still answers.</summary>
    public bool IsNew(HttpContext http) =>
        http.Features.Get<Connection>() is not { } connection || (ReferenceEquals(connection.Doors, _doors) && !connection.Doors.IsClosed(connection.Local));

    /// <summary>Has the browser (or the proxy) make a new connection after this answer.</summary>
    public static void Renew(HttpContext http) => http.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
}
