using System.Net;
using HomePort.Web.Https;

namespace HomePort.Tests.Https;

/// <summary>What HomePort says about ports below 1024. CI tries the real thing on the image (.github/scripts/test-low-ports.sh).</summary>
public sealed class LowPortsTests
{
    [Theory]
    [InlineData(443, "1024\n", "0000000000000000", false)]
    [InlineData(443, null, "0000000000000000", false)]
    [InlineData(443, null, "0000000000000400", true)]
    [InlineData(443, "1024\n", "00000000a80425fb", true)]
    [InlineData(443, "1024\n", "00000000a80421fb", false)]
    [InlineData(443, "0\n", "0000000000000000", true)]
    [InlineData(80, "443\n", "0000000000000000", false)]
    [InlineData(8443, null, "0000000000000000", true)]
    [InlineData(443, null, "?", true)]
    public void Knows_whether_a_port_may_be_opened(int port, string? firstFree, string rights, bool may) =>
        Assert.Equal(may, LowPorts.MayOpen(port, firstFree, ["Name:\tdotnet", "CapInh:\t0000000000000000", "CapPrm:\t" + rights, "CapEff:\t0000000000000000"]));

    [Fact]
    public void Opens_ordinary_ports_as_before()
    {
        using var socket = LowPorts.Listen(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.True(((IPEndPoint)socket.LocalEndPoint!).Port >= 1024);
    }
}
