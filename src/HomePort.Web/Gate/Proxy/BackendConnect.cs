using System.Net;
using System.Net.Sockets;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// "Allow a local backend" enforced where a name can't get around it: at connect time, on the addresses it resolves to.
/// Without it, HomePort only connects to an address that isn't loopback or link-local.
/// </summary>
internal static class BackendConnect
{
    /// <summary>Set on a request whose app allows a local backend (the health check and the address test).</summary>
    public static readonly HttpRequestOptionsKey<bool> AllowLocal = new("homeport.allowLocalBackend");

    /// <summary>A <see cref="SocketsHttpHandler.ConnectCallback"/> that refuses loopback and link-local addresses.</summary>
    public static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, bool allowLocal, CancellationToken cancellationToken)
    {
        var addresses = (await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken))
            .Where(address => allowLocal || !GateRules.IsLocal(address))
            .ToArray();
        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"{endpoint.Host} is a loopback or link-local address, and the app doesn't allow a local backend.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
