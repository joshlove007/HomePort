using System.Net;
using HomePort.Web.Https;

namespace HomePort.Tests.Https;

/// <summary>Which addresses HomePort takes for a visitor's on its own https (docs/https.md, "The address HomePort sees").</summary>
public sealed class HostNetworksTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("192.168.1.250");

    /// <summary>A container with an address on the home network (the default route) next to its bridge.</summary>
    private static readonly NetworkFacts TwoNetworks = new(
        [
            (IPAddress.Loopback, IPNetwork.Parse("127.0.0.0/8")), (Lan, IPNetwork.Parse("192.168.1.0/24")),
            (IPAddress.Parse("10.250.80.10"), IPNetwork.Parse("10.250.80.0/24")), (IPAddress.Parse("fe80::5"), IPNetwork.Parse("fe80::/64")),
        ],
        [IPAddress.Parse("192.168.1.254")], Container: true);

    [Theory]
    [InlineData("203.0.113.7", null)]
    [InlineData("::ffff:203.0.113.7", null)]
    [InlineData("2001:db8::1", null)]
    [InlineData("192.168.1.50", null)]
    [InlineData("192.168.1.250", nameof(UnknownPeer.ThisServer))]
    [InlineData("127.0.0.1", nameof(UnknownPeer.ThisServer))]
    [InlineData("::1", nameof(UnknownPeer.ThisServer))]
    [InlineData("192.168.1.254", nameof(UnknownPeer.Gateway))]
    [InlineData("192.168.1.1", nameof(UnknownPeer.Gateway))]
    [InlineData("::ffff:192.168.1.1", nameof(UnknownPeer.Gateway))]
    [InlineData("10.250.80.1", nameof(UnknownPeer.TrustedProxy))]
    [InlineData("10.250.80.77", nameof(UnknownPeer.ContainerNetwork))]
    [InlineData("fe80::1%3", nameof(UnknownPeer.ContainerNetwork))]
    [InlineData(null, nameof(UnknownPeer.None))]
    public void With_an_address_of_its_own_people_at_home_are_seen_and_go_betweens_are_not(string? peer, string? why) =>
        Check(peer, why, TwoNetworks, Lan);

    [Theory]
    [InlineData("192.168.1.50", nameof(UnknownPeer.ContainerNetwork))]
    [InlineData("192.168.1.1", nameof(UnknownPeer.Gateway))]
    [InlineData("203.0.113.7", null)]
    public void Without_saying_which_network_is_home_a_containers_own_networks_are_dockers(string peer, string? why) =>
        Check(peer, why, TwoNetworks, null);

    [Theory]
    [InlineData("192.168.1.50", null)]
    [InlineData("192.168.1.254", nameof(UnknownPeer.Gateway))]
    public void Outside_a_container_the_neighbors_are_people(string peer, string? why) =>
        Check(peer, why, TwoNetworks with { Container = false }, null);

    [Theory]
    [InlineData("192.168.1.50", nameof(UnknownPeer.CannotTell))]
    [InlineData("203.0.113.7", null)]
    public void When_the_networks_cant_be_read_nobody_is_at_home(string peer, string? why) =>
        Check(peer, why, null, Lan);

    [Fact]
    public void This_machines_networks_can_be_read()
    {
        var facts = new HostNetworks(TimeProvider.System).Facts;
        Assert.Contains(facts!.Own, own => own.Address.Equals(IPAddress.Loopback));
    }

    private static void Check(string? peer, string? why, NetworkFacts? facts, IPAddress? bound)
    {
        var networks = new HostNetworks(TimeProvider.System) { Read = () => facts };
        var (client, reason) = networks.Client(peer is null ? null : IPAddress.Parse(peer), new HttpsSettings { Address = bound?.ToString() }, [IPNetwork.Parse("10.250.80.1/32")]);
        Assert.Equal(why, reason?.ToString());
        Assert.Equal(why is null ? HostNetworks.Plain(IPAddress.Parse(peer!)) : null, client);
    }
}
