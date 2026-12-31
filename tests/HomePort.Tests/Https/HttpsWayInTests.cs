using HomePort.Web.Https;

namespace HomePort.Tests.Https;

/// <summary>Which address the HTTPS page names when a change closes its own.</summary>
public sealed class HttpsWayInTests
{
    private const string Public = "https://portal.example.com";
    private const string Own = "https://portal.example.com:8443";

    [Theory]
    // Off: through the proxy, which has to have the name when it's the one this page uses.
    [InlineData(Own, "https", "off", 8443, null, Public, "through your reverse proxy.")]
    [InlineData(Public, "https", "off", 8443, null, Public, "let it lead to the proxy again first")]
    [InlineData("https://192.168.1.10:8443", "https", "off", 8443, null, Public, "through your reverse proxy.")]
    // Another port: the public name, because a change is only confirmed there. Unless Docker gives ports other numbers.
    [InlineData(Own, "https", "testing", 9443, null, "https://portal.example.com:9443", "over HomePort's own HTTPS.")]
    [InlineData("https://192.168.1.10:8443", "https", "testing", 9443, null, "https://portal.example.com:9443", "over HomePort's own HTTPS.")]
    [InlineData(Own, "https", "testing", 443, null, Public, "over HomePort's own HTTPS.")]
    [InlineData("https://portal.example.com:8444", "https", "testing", 9443, null, null, "https://portal.example.com with the number that Docker or your router gives port 9443 outside, like https://portal.example.com:9443.")]
    [InlineData(Own, "https", "testing", 9443, "192.168.1.10", "https://portal.example.com:9443", "That name has to lead to 192.168.1.10.")]
    // An address: the name goes on working, an address doesn't confirm anything.
    [InlineData(Own, "https", "testing", 8443, "192.168.1.10", null, null)]
    [InlineData("https://192.168.1.10:8443", "https", "testing", 8443, "192.168.1.10", Own, "That name has to lead to 192.168.1.10.")]
    // Opened over http: only an address that's chosen closes it there.
    [InlineData(Public, "http", "off", 8443, null, null, null)]
    [InlineData(Public, "http", "testing", 9443, "192.168.1.10", null, null)]
    [InlineData("http://192.168.1.10:8080", "http", "testing", 8443, "192.168.1.10", Public, "through your reverse proxy.")]
    [InlineData("http://192.168.1.20:8080", "http", "testing", 8443, "192.168.1.10", null, null)]
    [InlineData(Own, null, "off", 8443, null, null, null)]
    [InlineData(Own, "https", "testing", 8443, null, null, null)]
    public void The_page_names_where_to_go_on(string page, string? door, string state, int port, string? address, string? url, string? words)
    {
        var way = After(page, door, state, port, address, Public);
        Assert.Equal((url, words is null), (way?.Url, way is null));
        Assert.Contains(words ?? string.Empty, way?.Words ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("off", 8443, null, null, "HomePort's http port (8080) on this server's address, like http://192.168.1.10:8080.")]
    [InlineData("off", 8443, "192.168.1.30", null, "another address of this server than 192.168.1.30")]
    [InlineData("testing", 9443, null, "https://192.168.1.10:9443", "")]
    public void Without_a_public_address_it_says_which_port_and_what_it_looks_like(string state, int port, string? address, string? url, string words)
    {
        var way = After("https://192.168.1.10:8443", "https", state, port, address, null)!;
        Assert.Equal(url, way.Url);
        Assert.Contains(words, way.Words, StringComparison.Ordinal);
    }

    [Theory]
    // It's confirmed through the proxy, also when this page goes on working.
    [InlineData(Public, "https", "testing", Public, "let it lead to the proxy again first", false)]
    [InlineData(Public, "https", "off", Public, "let it lead to the proxy again first", true)]
    [InlineData("https://192.168.1.10:8443", "https", "testing", Public, "through your reverse proxy.", false)]
    [InlineData(Public, "http", "testing", null, null, false)]
    [InlineData(Public, "https", "on", null, null, false)]
    public void Going_back_from_on_is_confirmed_through_the_proxy(string page, string door, string state, string? url, string? words, bool closes)
    {
        var way = After(page, door, state, 8443, null, Public, HttpsState.On);
        Assert.Equal((url, closes), (way?.Url, way?.Closes ?? false));
        Assert.Contains(words ?? string.Empty, way?.Words ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Turning_it_on_is_confirmed_on_the_page_itself() => Assert.Null(After(Public, "https", "on", 8443, null, Public));

    private static HttpsWayIn? After(string page, string? door, string state, int port, string? address, string? publicUrl, HttpsState before = HttpsState.Testing) => HttpsWayIn.After(
        new HttpsSettings { State = before }, new HttpsSettings { State = Enum.Parse<HttpsState>(state, ignoreCase: true), Port = port, Address = address },
        new Uri(page + "/"), door is null ? null : Enum.Parse<VisitorDoor>(door, ignoreCase: true), publicUrl, publicUrl is null ? null : new Uri(publicUrl).IdnHost, [8080]);
}
