using System.Net;
using System.Net.Sockets;
using HomePort.Web.AdminApi;
using HomePort.Web.Certificates;
using Microsoft.AspNetCore.Connections;

namespace HomePort.Web.Https;

/// <summary>
/// A connection on one of HomePort's own two outside ports, as opposed to the http port a reverse proxy uses. It's a feature
/// of the connection, so every request on it can be told apart (<see cref="EdgeRequests"/>), whatever it says about itself.
/// </summary>
internal sealed class EdgeConnection(bool isRedirect, TimeProvider time)
{
    /// <summary>Requests per second a connection may keep up. A page's own burst is far below <see cref="Burst"/>.</summary>
    public const int PerSecond = 200;
    public const int Burst = 2000;

    private readonly Lock _lock = new();
    private double _left = Burst;
    private long _last = time.GetTimestamp();

    /// <summary>The plain http port that only sends people to https.</summary>
    public bool IsRedirect => isRedirect;

    /// <summary>The stored certificate it was set up with; null for one HomePort made up for the moment.</summary>
    public ServedCertificate? Certificate { get; set; }

    /// <summary>Counts a request; false when this connection asks too fast.</summary>
    public bool TakeRequest()
    {
        lock (_lock)
        {
            var now = time.GetTimestamp();
            _left = Math.Min(Burst, _left + (time.GetElapsedTime(_last, now).TotalSeconds * PerSecond));
            _last = now;
            if (_left < 1)
            {
                return false;
            }

            _left--;
            return true;
        }
    }
}

/// <summary>
/// How many connections the outside ports take, before any TLS work: per address (an IPv6 /64 counts as one) and in all. An
/// address that stands for many people (<see cref="HostNetworks"/>) isn't limited by itself, but all of those together never
/// take every place.
/// </summary>
internal sealed class EdgeLimits(HostNetworks networks, EdgeListeners listeners, HomePort.Web.Hosting.HomePortOptions options, TimeProvider time)
{
    public const int PerAddress = 500;
    public const int Total = 4096;

    /// <summary>For every visitor whose address is unknown, together.</summary>
    public const int ForUnknown = Total * 3 / 4;

    /// <summary>Kept for people at home, so a flood from the internet doesn't keep the Admin out.</summary>
    public const int ForHome = 256;

    // Stands for everybody whose address is unknown.
    private static readonly IPAddress Unknown = IPAddress.None;

    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, int> _open = [];
    private int _total;

    /// <summary>Tests make them small.</summary>
    public (int PerAddress, int Total, int ForUnknown, int ForHome) Limits { get; set; } = (PerAddress, Total, ForUnknown, ForHome);

    public async Task RunAsync(ConnectionContext connection, bool isRedirect, ConnectionDelegate next)
    {
        var peer = connection.RemoteEndPoint as IPEndPoint;
        if (listeners.IsProbe(peer))
        {
            connection.Abort();
            return;
        }

        var (client, _) = networks.Client(peer?.Address, listeners.Settings.Bound, options.Address.Networks);
        var key = client is null ? Unknown : KeyOf(client);
        if (!Open(key, atHome: client is not null && SetupOptions.IsLocal(client)))
        {
            connection.Abort(new ConnectionAbortedException("Too many connections."));
            return;
        }

        try
        {
            connection.Features.Set(new EdgeConnection(isRedirect, time));
            await next(connection);
        }
        finally
        {
            Close(key);
        }
    }

    internal int OpenNow
    {
        get
        {
            lock (_lock)
            {
                return _total;
            }
        }
    }

    internal static IPAddress KeyOf(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? HostNetworks.NetworkOf(address, 64).BaseAddress : address;

    private bool Open(IPAddress key, bool atHome)
    {
        lock (_lock)
        {
            var mine = _open.GetValueOrDefault(key);
            if (_total >= Limits.Total + (atHome ? Limits.ForHome : 0) || mine >= (key.Equals(Unknown) ? Limits.ForUnknown : Limits.PerAddress))
            {
                return false;
            }

            _total++;
            _open[key] = mine + 1;
            return true;
        }
    }

    private void Close(IPAddress key)
    {
        lock (_lock)
        {
            _total--;
            if (--_open[key] == 0)
            {
                _open.Remove(key);
            }
        }
    }
}
