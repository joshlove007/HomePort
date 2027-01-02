using System.Net;
using System.Net.Sockets;
using HomePort.Web.AdminApi;
using HomePort.Web.Hosting;
using HomePort.Web.Https;
using IPNetwork = System.Net.IPNetwork;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The network "Add my current network" on Admin &gt; Gate would add, or why there's none to add. A LAN network lets everyone
/// on it in without signing in, so when in doubt there's no suggestion: an admin who knows better can still type one.
/// </summary>
/// <param name="Network">The network to add, such as <c>192.168.1.0/24</c>; null when there's none.</param>
/// <param name="Text">Where the visitor is, or why there's no suggestion.</param>
public sealed record HomeNetwork(string? Network, string Text)
{
    private const string TypeIt = "If you know your home network, type it above.";

    // Private ranges that container tools, virtual machines and clusters hand out by themselves. A proxy in one of them can
    // pass on an address from there, which HomePort can't recognize by its own network cards.
    private static readonly IPNetwork[] ContainerRanges =
    [
        IPNetwork.Parse("172.16.0.0/12"), // Docker
        IPNetwork.Parse("192.168.65.0/24"), // Docker Desktop
        IPNetwork.Parse("10.88.0.0/15"), // Podman
        IPNetwork.Parse("10.42.0.0/15"), // K3s
        IPNetwork.Parse("10.244.0.0/16"), // Kubernetes
    ];

    private static readonly IPNetwork Shared = IPNetwork.Parse("100.64.0.0/10");
    private static readonly IPNetwork Local = IPNetwork.Parse("169.254.0.0/16");
    private static readonly IPNetwork UniqueLocal = IPNetwork.Parse("fd00::/8");

    /// <summary>For the person who sent <paramref name="http"/>.</summary>
    public static HomeNetwork For(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var visitor = EdgeRequests.Describe(http);
        var trusted = TrustedProxy.Networks(http, http.RequestServices.GetRequiredService<HomePortOptions>());
        var networks = http.RequestServices.GetRequiredService<HostNetworks>();
        if (visitor.Why is { } unknown || !IPAddress.TryParse(visitor.Address, out var address))
        {
            return new(null, Why(visitor.Why ?? UnknownPeer.None, visitor.Peer));
        }

        // HomePort's own https already judged its connection. On the http port an address may still be a proxy's.
        if (!EdgeRequests.Is(http))
        {
            if (EdgeRequests.PassesOnSomeoneElse(http, address))
            {
                return new(null, Why(UnknownPeer.UnlistedProxy, visitor.Address));
            }

            if (networks.Client(address, http.RequestServices.GetRequiredService<EdgeListeners>().Settings, trusted).Why is { } why)
            {
                return new(null, Why(why, visitor.Address));
            }
        }

        return For(address, networks.Facts);
    }

    /// <summary>For a visitor whose own address is <paramref name="address"/>, as far as the connection can tell.</summary>
    internal static HomeNetwork For(IPAddress address, NetworkFacts? facts)
    {
        address = HostNetworks.Plain(address);
        if (address.IsIPv6LinkLocal || Local.Contains(address))
        {
            return new(null, $"You're at {address}, an address devices give themselves, so it doesn't say which network you're on. {TypeIt}");
        }

        if (Shared.Contains(address))
        {
            return new(null, $"You're at {address}. A VPN such as Tailscale uses that range, and so do internet providers for many customers at once, so HomePort doesn't suggest it. {TypeIt}");
        }

        if (!SetupOptions.IsLocal(address) || (address.IsIPv6UniqueLocal && !UniqueLocal.Contains(address)))
        {
            return new(null, $"You're at {address}, a public address, not one from a home network. You may be away from home, or your router or a proxy hides your address at home. " + TypeIt);
        }

        if (ContainerRanges.Any(range => range.Contains(address)))
        {
            return new(null, Why(UnknownPeer.ContainerNetwork, address.ToString()));
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var v6 = HostNetworks.NetworkOf(address, 64);
            var last = address.GetAddressBytes();
            return last.AsSpan(8, 7).IndexOfAnyExcept((byte)0) < 0 && last[15] <= 1
                ? new(null, Why(UnknownPeer.Gateway, address.ToString()))
                : Found(address, v6);
        }

        // The network HomePort shares with them when that's a home's size, else the usual one.
        var shared = facts?.Own.Where(own => own.Network.PrefixLength is >= 20 and <= 29 && own.Network.Contains(address)).Select(own => (IPNetwork?)own.Network).FirstOrDefault();
        var network = shared ?? HostNetworks.NetworkOf(address, 24);
        // Routers and Docker's gateways take the first address, some routers the last. Whoever comes in through one looks the same.
        return address.Equals(HostNetworks.First(network)) || address.GetAddressBytes()[3] is 0 or 1 or 254 or 255
            ? new(null, Why(UnknownPeer.Gateway, address.ToString()))
            : Found(address, network);
    }

    /// <summary>Whether every address of the suggestion is on <paramref name="lan"/> (the field's text) already.</summary>
    public bool IsOn(string? lan) => Network is not null && Covers(GateRules.ParseNetworks(GateRules.SplitList(lan)).Networks, IPNetwork.Parse(Network));

    /// <summary><paramref name="lan"/> (the field's text) with the suggestion on a line of its own.</summary>
    public string AddTo(string? lan) => string.IsNullOrWhiteSpace(lan) ? Network! : lan.TrimEnd() + Environment.NewLine + Network;

    /// <summary>
    /// Whether <paramref name="networks"/> together hold every address of <paramref name="network"/>: two halves count as the
    /// whole. IPv4 and IPv6 are apart, as the gate sees them (<see cref="GateRules.ParseNetworks"/> has IPv4 in its own form).
    /// </summary>
    internal static bool Covers(IReadOnlyList<IPNetwork> networks, IPNetwork network)
    {
        if (networks.Any(own => own.PrefixLength <= network.PrefixLength && own.Contains(network.BaseAddress)))
        {
            return true;
        }

        // Only smaller ones can still add up to it, each half by itself.
        IPNetwork[] inside = [.. networks.Where(own => own.PrefixLength > network.PrefixLength && network.Contains(own.BaseAddress))];
        if (inside.Length < 2)
        {
            return false;
        }

        var (length, upper) = (network.PrefixLength + 1, network.BaseAddress.GetAddressBytes());
        upper[network.PrefixLength / 8] |= (byte)(0x80 >> (network.PrefixLength % 8));
        return Covers(inside, new IPNetwork(network.BaseAddress, length)) && Covers(inside, new IPNetwork(new IPAddress(upper), length));
    }

    private static HomeNetwork Found(IPAddress address, IPNetwork network) => new(network.ToString(), $"You're at {address}, on the network {network}.");

    private static string Why(UnknownPeer why, string? address)
    {
        var at = address is null ? string.Empty : $" ({address})";
        return why switch
        {
            UnknownPeer.TrustedProxy => $"HomePort only sees your reverse proxy's address{at}, so it can't tell which network you're on. The proxy has to send X-Forwarded-For, and Address and network should list the proxy alone, not your whole network. {TypeIt}",
            UnknownPeer.UnlistedProxy => $"You came through a proxy{at} that HomePort doesn't trust to say who you are. Add it on Address and network, then come back. {TypeIt}",
            UnknownPeer.Tunnel => $"You came through a tunnel or proxy{at}, so HomePort can't tell which network you're on. {TypeIt}",
            UnknownPeer.ThisServer => $"You came from the server HomePort runs on{at}: you're using it there, or a proxy on it doesn't say who you are. {TypeIt}",
            UnknownPeer.Gateway => $"HomePort sees an address that usually belongs to a router or to Docker{at}, not yours. Visitors from the internet can look the same, so HomePort doesn't suggest that network. {TypeIt}",
            UnknownPeer.ContainerNetwork => $"HomePort sees an address from a range that containers use{at}, not a home network it can be sure of. {TypeIt}",
            _ => $"HomePort can't tell which network you're on{at}. {TypeIt}",
        };
    }
}
