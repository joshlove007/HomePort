using System.Net;
using HomePort.Data;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Https;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>"Add my current network" on Admin &gt; Gate (docs/gate.md "LAN networks"): what it suggests, and when it doesn't.</summary>
public sealed class HomeNetworkTests
{
    private static readonly NetworkFacts Server = new(
        [(IPAddress.Parse("192.168.1.10"), IPNetwork.Parse("192.168.1.0/24")), (IPAddress.Parse("10.5.4.10"), IPNetwork.Parse("10.5.4.0/22")), (IPAddress.Parse("10.0.0.9"), IPNetwork.Parse("10.0.0.0/8"))],
        [IPAddress.Parse("192.168.1.1")], Container: false);

    [Theory]
    [InlineData("192.168.1.50", "192.168.1.0/24")]
    [InlineData("::ffff:192.168.1.50", "192.168.1.0/24")]
    [InlineData("192.168.20.7", "192.168.20.0/24")]
    [InlineData("10.5.6.20", "10.5.4.0/22")]
    [InlineData("10.77.1.20", "10.77.1.0/24")]
    [InlineData("fd12:3456:789a:1::20", "fd12:3456:789a:1::/64")]
    public void A_private_address_gives_its_own_network(string address, string network)
    {
        var found = HomeNetwork.For(IPAddress.Parse(address), Server);
        Assert.Equal(network, found.Network);
        Assert.Contains(network, found.Text, StringComparison.Ordinal);
        Assert.Null(GateRules.TooWide(network));
        Assert.True(GateRules.ParseNetworks([network]).Networks[0].Contains(HostNetworks.Plain(IPAddress.Parse(address))));
    }

    [Theory]
    [InlineData("203.0.113.7", "public address")]
    [InlineData("2001:db8::7", "public address")]
    [InlineData("fc00::7", "public address")]
    [InlineData("100.100.1.2", "Tailscale")]
    [InlineData("169.254.3.4", "give themselves")]
    [InlineData("fe80::7%3", "give themselves")]
    [InlineData("172.18.0.5", "containers")]
    [InlineData("172.17.0.1", "containers")]
    [InlineData("10.88.0.4", "containers")]
    [InlineData("192.168.32.1", "router or to Docker")]
    [InlineData("192.168.20.254", "router or to Docker")]
    [InlineData("fd12:3456:789a:1::1", "router or to Docker")]
    public void Anything_else_gives_none_and_says_why(string address, string why)
    {
        var none = HomeNetwork.For(IPAddress.Parse(address), Server);
        Assert.Null(none.Network);
        Assert.Contains(why, none.Text, StringComparison.Ordinal);
        Assert.False(none.IsOn("192.168.0.0/16"));
    }

    [Theory]
    [InlineData("", false, "192.168.1.0/24")]
    [InlineData("10.0.0.0/8", false, "10.0.0.0/8|192.168.1.0/24")]
    [InlineData("192.168.1.0/25", false, "192.168.1.0/25|192.168.1.0/24")]
    [InlineData("192.168.0.0/16", true, null)]
    [InlineData("10.0.0.0/8, 192.168.1.0/24", true, null)]
    public void It_goes_on_a_line_of_its_own_unless_its_covered(string lan, bool on, string? after)
    {
        var found = HomeNetwork.For(IPAddress.Parse("192.168.1.50"), Server);
        Assert.Equal(on, found.IsOn(lan));
        if (after is not null)
        {
            Assert.Equal(after.Split('|'), GateRules.SplitList(found.AddTo(lan)));
            Assert.True(found.IsOn(found.AddTo(lan)));
        }
    }

    [Theory]
    // The proxy (10.9.0.1, trusted) says who it is; anyone else's word doesn't count.
    [InlineData("10.9.0.1", "X-Forwarded-For: 192.168.1.50", "Add my current network (192.168.1.0/24)")]
    [InlineData("10.9.0.1", "X-Forwarded-For: 192.168.1.50; X-Real-IP: 192.168.1.50", "Add my current network (192.168.1.0/24)")]
    [InlineData("192.168.1.50", null, "Add my current network (192.168.1.0/24)")]
    [InlineData("10.9.0.1", null, "only sees your reverse proxy")]
    [InlineData("10.9.0.1", "X-Forwarded-For: 203.0.113.7", "a public address")]
    [InlineData("10.9.0.1", "X-Forwarded-For: 203.0.113.7, 192.168.1.5", "came through a proxy (192.168.1.5)")]
    [InlineData("10.9.0.1", "X-Forwarded-For: 192.168.1.5; CF-Connecting-IP: 203.0.113.7", "came through a proxy (192.168.1.5)")]
    [InlineData("192.168.1.5", "X-Forwarded-For: 192.168.1.50", "came through a proxy (192.168.1.5)")]
    [InlineData("192.168.1.5", "X-Real-IP: 192.168.1.50", "came through a proxy (192.168.1.5)")]
    [InlineData("192.168.1.5", "Via: 1.1 proxy", "came through a proxy (192.168.1.5)")]
    [InlineData("192.168.1.10", null, "the server HomePort runs on")]
    [InlineData("192.168.1.1", null, "router or to Docker")]
    public async Task The_page_shows_it_before_anything_is_saved(string peer, string? headers, string shown)
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com"), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32")] };
        factory.Services.GetRequiredService<HostNetworks>().Read = () => Server;
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("network-admin", GroupLevels.Admin));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/gate");
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, peer);
        foreach (var header in headers?.Split("; ") ?? [])
        {
            var parts = header.Split(": ", 2);
            Assert.True(request.Headers.TryAddWithoutValidation(parts[0], parts[1]));
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var card = page[page.IndexOf("id=\"hp-my-network\"", StringComparison.Ordinal)..][..2500];
        Assert.Contains(shown, card, StringComparison.Ordinal);
        Assert.Equal(shown.StartsWith("Add ", StringComparison.Ordinal), card.Contains("Add my current network", StringComparison.Ordinal));
    }
}
