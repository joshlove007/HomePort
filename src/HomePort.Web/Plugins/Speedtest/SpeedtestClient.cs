using System.Net;
using System.Net.Sockets;

namespace HomePort.Web.Plugins.Speedtest;

/// <summary>
/// The caller's address as the speed test shows and stores it. It comes from the connection, which HomePort's
/// forwarded-headers handling has already set from <c>X-Forwarded-For</c> when (and only when) a trusted proxy sent it.
/// </summary>
internal static class SpeedtestClient
{
    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
    ];

    /// <summary>IPv4-mapped IPv6 addresses (<c>::ffff:1.2.3.4</c>) as plain IPv4.</summary>
    public static IPAddress? Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    /// <summary>The text <c>getIP</c> answers: the address, plus a note for localhost and private networks.</summary>
    public static string Describe(IPAddress? address)
    {
        address = Normalize(address);
        if (address is null)
        {
            return "unknown";
        }

        var note = IPAddress.IsLoopback(address) ? "localhost"
            : PrivateNetworks.Any(network => network.Contains(address)) ? "private network"
            : null;
        return note is null ? address.ToString() : $"{address} ({note})";
    }

    /// <summary>
    /// What a stored result keeps: the network, never the full address (IPv4 /24, IPv6 /48), for example
    /// <c>203.0.113.0/24</c>.
    /// </summary>
    public static string? Network(IPAddress? address)
    {
        address = Normalize(address);
        if (address is null)
        {
            return null;
        }

        var prefix = address.AddressFamily == AddressFamily.InterNetwork ? 24 : 48;
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, prefix / 8, bytes.Length - (prefix / 8));
        return $"{new IPAddress(bytes)}/{prefix}";
    }
}
