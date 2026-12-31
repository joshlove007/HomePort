using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using HomePort.Web.AdminApi;
using HomePort.Web.Hosting;

namespace HomePort.Web.Https;

/// <summary>Why a connection's address says nothing about who the visitor is.</summary>
public enum UnknownPeer
{
    /// <summary>The connection has no address.</summary>
    None,

    /// <summary>It's a proxy from Address and network, which forwards other people.</summary>
    TrustedProxy,

    /// <summary>It's this server (or container) itself.</summary>
    ThisServer,

    /// <summary>It's a router or Docker's gateway, which puts its own address in the place of the visitor's.</summary>
    Gateway,

    /// <summary>It's on one of the container's own networks, where only Docker and other containers are.</summary>
    ContainerNetwork,

    /// <summary>It forwards other people but isn't a proxy HomePort knows: a tunnel or another reverse proxy at home.</summary>
    UnlistedProxy,

    /// <summary>An Admin said it's a tunnel or proxy that sends others here without saying so (<see cref="HttpsSettings.Tunnels"/>).</summary>
    Tunnel,

    /// <summary>HomePort couldn't read this machine's networks, so it can't tell.</summary>
    CannotTell,
}

/// <param name="Own">This machine's addresses, each with its network.</param>
/// <param name="Gateways">The routers in its route table.</param>
/// <param name="Container">HomePort runs in a container.</param>
/// <param name="Cards">The addresses again, by network interface.</param>
internal sealed record NetworkFacts(
    IReadOnlyList<(IPAddress Address, IPNetwork Network)> Own, IReadOnlyList<IPAddress> Gateways, bool Container, IReadOnlyList<IReadOnlyList<IPAddress>>? Cards = null)
{
    /// <summary>The addresses of the interface that has <paramref name="address"/>, that one included.</summary>
    public IReadOnlyList<IPAddress> CardOf(IPAddress address) => Cards?.FirstOrDefault(card => card.Contains(address)) ?? [address];
}

/// <summary>
/// Which addresses can't be a visitor's (docs/https.md, "The address HomePort sees"). Docker and home routers may put their
/// own private address in the place of a visitor's from the internet, who would then pass for someone at home. So an address
/// that can be one of theirs is unknown: it's never on the LAN and never in a token's allowed networks. When in doubt it's
/// unknown, which only costs people at home a sign-in.
/// </summary>
internal sealed class HostNetworks(TimeProvider time)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);

    /// <summary>How long an address that forwarded someone counts as a proxy after the last time.</summary>
    public static readonly TimeSpan ForwarderFor = TimeSpan.FromHours(1);

    // Private addresses only, so there are never many. Full, the one that was quiet for longest makes room.
    private const int MaxForwarders = 1000;

    private readonly Dictionary<IPAddress, long> _forwarders = [];
    private Tuple<NetworkFacts?, long>? _facts;

    /// <summary>Reads the machine's networks; tests set it.</summary>
    public Func<NetworkFacts?> Read { get; set; } = ReadHost;

    /// <summary>What's known now, or null when it can't be read.</summary>
    public NetworkFacts? Facts
    {
        get
        {
            var known = Volatile.Read(ref _facts);
            if (known is null || time.GetElapsedTime(known.Item2) >= KeepFor)
            {
                known = Tuple.Create(Read(), time.GetTimestamp());
                Volatile.Write(ref _facts, known);
            }

            return known.Item1;
        }
    }

    /// <summary>Forgets what was read, so the next look is fresh.</summary>
    public void Refresh() => Volatile.Write(ref _facts, null);

    /// <summary>
    /// A private address said it forwards someone. What it says isn't believed, but the address isn't the visitor's then: they
    /// may be anyone on the internet. Someone at home who makes that up only loses their own "at home".
    /// </summary>
    public void NoteForwarder(IPAddress peer)
    {
        lock (_forwarders)
        {
            if (_forwarders.Count >= MaxForwarders && !_forwarders.ContainsKey(peer))
            {
                _forwarders.Remove(_forwarders.MinBy(forwarder => forwarder.Value).Key);
            }

            _forwarders[peer] = time.GetTimestamp();
        }
    }

    private bool IsForwarder(IPAddress address)
    {
        lock (_forwarders)
        {
            return _forwarders.TryGetValue(address, out var last) && time.GetElapsedTime(last) < ForwarderFor;
        }
    }

    /// <summary>The visitor's address when <paramref name="peer"/> can be one, else why not.</summary>
    public (IPAddress? Client, UnknownPeer? Why) Client(IPAddress? peer, HttpsSettings settings, IReadOnlyList<IPNetwork> trustedProxies)
    {
        var bound = settings.Bound;
        if (peer is null)
        {
            return (null, UnknownPeer.None);
        }

        var address = Plain(peer);
        if (UntrustedProxyWarning.IsTrusted(address, trustedProxies))
        {
            return (null, UnknownPeer.TrustedProxy);
        }

        if (settings.IsTunnel(address))
        {
            return (null, UnknownPeer.Tunnel);
        }

        if (IPAddress.IsLoopback(address))
        {
            return (null, UnknownPeer.ThisServer);
        }

        if (IsForwarder(address))
        {
            return (null, UnknownPeer.UnlistedProxy);
        }

        if (Facts is not { } facts)
        {
            // Only a private address can pass for someone at home.
            return SetupOptions.IsLocal(address) ? (null, UnknownPeer.CannotTell) : (address, null);
        }

        if (facts.Own.Any(own => own.Address.Equals(address)))
        {
            return (null, UnknownPeer.ThisServer);
        }

        if (facts.Gateways.Contains(address) || facts.Own.Any(own => address.Equals(First(own.Network))))
        {
            return (null, UnknownPeer.Gateway);
        }

        // Docker only routes to a container's bridge, so whoever is on it is Docker or another container. A container with an
        // address of its own on the home network is told so (HttpsSettings.Address); its neighbors there are people.
        return facts.Container && facts.Own.Any(own => own.Network.Contains(address) && !(bound is not null && own.Network.Contains(bound)))
            ? (null, UnknownPeer.ContainerNetwork)
            : (address, null);
    }

    internal static IPAddress Plain(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
        : address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0 ? new IPAddress(address.GetAddressBytes())
        : address;

    /// <summary>
    /// A network's first address, where Docker puts a bridge's gateway and most homes have the router. The route table only has
    /// the gateway of one of a container's networks.
    /// </summary>
    internal static IPAddress? First(IPNetwork network)
    {
        if (network.BaseAddress.AddressFamily != AddressFamily.InterNetwork || network.PrefixLength > 30)
        {
            return null;
        }

        var bytes = network.BaseAddress.GetAddressBytes();
        bytes[3]++;
        return new IPAddress(bytes);
    }

    internal static IPNetwork NetworkOf(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        }

        return new IPNetwork(new IPAddress(bytes), prefix);
    }

    private static NetworkFacts? ReadHost()
    {
        try
        {
            var up = NetworkInterface.GetAllNetworkInterfaces().Where(card => card.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown)
                .Select(card => card.GetIPProperties()).ToList();
            return new NetworkFacts(
                [.. up.SelectMany(card => card.UnicastAddresses).Select(own => (Plain(own.Address), NetworkOf(Plain(own.Address), own.PrefixLength)))],
                [.. up.SelectMany(card => card.GatewayAddresses).Select(gateway => Plain(gateway.Address))
                    .Where(gateway => !gateway.Equals(IPAddress.Any) && !gateway.Equals(IPAddress.IPv6Any)).Distinct()],
                Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true",
                [.. up.Select(card => card.UnicastAddresses.Select(own => Plain(own.Address)).ToList())]);
        }
        catch (Exception exception) when (exception is NetworkInformationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }
}
