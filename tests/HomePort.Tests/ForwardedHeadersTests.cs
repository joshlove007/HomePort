using System.Net;
using HomePort.Web.Hosting;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

public sealed class ForwardedHeadersTests
{
    [Fact]
    public async Task Headers_from_an_untrusted_address_are_ignored_and_logged_once()
    {
        using var factory = new HomePortFactory();
        using var client = factory.AnonymousClient();

        var first = await AdminRedirectAsync(client, from: "192.168.1.50");
        var second = await AdminRedirectAsync(client, from: "192.168.1.51");

        Assert.Equal("http://localhost/signin?rd=%2Fadmin", first);
        Assert.Equal("http://localhost/signin?rd=%2Fadmin", second);
        var warning = Assert.Single(factory.Logs.Entries, e => e.Category == typeof(UntrustedProxyWarning).FullName);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("192.168.1.50", warning.Message, StringComparison.Ordinal);
        Assert.Contains("TrustedProxyNetworks", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Headers_from_a_configured_proxy_network_are_honoured_except_x_forwarded_host()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:TrustedProxyNetworks:0", "10.0.0.0/8")] };
        using var client = factory.AnonymousClient();

        var location = await AdminRedirectAsync(client, from: "10.1.2.3");
        var withHost = await AdminRedirectAsync(client, from: "10.1.2.3", host: "homepage.example.com");

        // A proxy may pass on whatever X-Forwarded-Host a client sent, so the host is the one in Host.
        Assert.Equal("https://localhost/signin?rd=%2Fadmin", location);
        Assert.Equal("https://homepage.example.com/signin?rd=%2Fadmin", withHost);
        Assert.DoesNotContain(factory.Logs.Entries, e => e.Category == typeof(UntrustedProxyWarning).FullName);
    }

    [Fact]
    public void Loopback_is_the_only_default()
    {
        var networks = new HomePortOptions().GetTrustedProxyNetworks();

        Assert.True(UntrustedProxyWarning.IsTrusted(IPAddress.Loopback, networks));
        Assert.True(UntrustedProxyWarning.IsTrusted(IPAddress.IPv6Loopback, networks));
        Assert.False(UntrustedProxyWarning.IsTrusted(IPAddress.Parse("192.168.1.10"), networks));
        Assert.False(UntrustedProxyWarning.IsTrusted(IPAddress.Parse("172.17.0.1"), networks));
    }

    private static async Task<string?> AdminRedirectAsync(HttpClient client, string from, string? host = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin", UriKind.Relative));
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        request.Headers.Add(HomePortFactory.RemoteAddressHeader, from);
        request.Headers.Add("X-Forwarded-For", "203.0.113.9");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "portal.example.com");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location?.ToString();
    }
}
