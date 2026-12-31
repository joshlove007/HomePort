using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>HomePort on a real loopback port with a public address, an additional host and no shared cookie domain.</summary>
public sealed class PageConnectionFixture : IAsyncLifetime
{
    public HomePortFactory Factory { get; } = new()
    {
        Settings = [("HomePort:PublicUrl", "https://portal.example.com:8443"), ("HomePort:AdditionalHosts:0", "alias.example.com")],
    };

    public Uri Address { get; private set; } = null!;

    public ValueTask InitializeAsync()
    {
        Factory.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        Factory.StartServer();
        Address = new Uri(Factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => Factory.DisposeAsync();
}

/// <summary>
/// HomePort's interactive pages talk to it over <c>/_blazor</c>. These open that connection as a browser does (a real
/// WebSocket and the same first messages, or long polling), from HomePort's own addresses and from others.
/// </summary>
public sealed partial class PageConnectionOriginTests(PageConnectionFixture fixture) : IClassFixture<PageConnectionFixture>
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("portal.example.com:8443", "https://portal.example.com:8443")]
    // A proxy that passes the host without its port ($host in nginx).
    [InlineData("portal.example.com", "https://portal.example.com:8443")]
    [InlineData("alias.example.com", "https://alias.example.com")]
    [InlineData("alias.example.com:9443", "https://alias.example.com:9443")]
    [InlineData("alias.example.com", null)]
    public async Task HomePorts_own_pages_connect_and_run(string host, string? origin)
    {
        var (_, cookie) = await SignInAsync(GroupLevels.Admin);

        var page = await RunPageAsync(host, origin, cookie, await MarkersAsync(cookie));

        Assert.Contains("Add app", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://elsewhere.example.net")]
    [InlineData("https://app.example.com")]
    [InlineData("https://portal.example.com:9999")]
    [InlineData("http://portal.example.com")]
    [InlineData("http://portal.example.com:8443")]
    [InlineData("https://portal.example.com.example.net")]
    [InlineData("null")]
    [InlineData("not an origin")]
    public async Task Any_other_address_is_refused(string origin)
    {
        var (_, session) = await SignInAsync(GroupLevels.Admin);
        var markers = await MarkersAsync(session);

        Assert.Equal("refused (403)", await OutcomeAsync(session));
        Assert.Equal("refused (403)", await OutcomeAsync(await OrganizrCookieAsync()));

        async Task<string> OutcomeAsync(string cookie)
        {
            try
            {
                var page = await RunPageAsync("portal.example.com", origin, cookie, markers);
                return page.Contains("Add app", StringComparison.Ordinal) ? "ran the page" : "connected";
            }
            catch (WebSocketException refused) when (refused.Message.Contains("403", StringComparison.Ordinal))
            {
                return "refused (403)";
            }
        }
    }

    [Fact]
    public async Task Long_polling_works_from_homeports_own_pages_and_not_from_others()
    {
        var (_, cookie) = await SignInAsync(GroupLevels.Admin);
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = fixture.Address };
        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? origin, string? body = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
            request.Headers.Host = "alias.example.com";
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("Cookie", cookie);
            if (origin is not null)
            {
                request.Headers.TryAddWithoutValidation("Origin", origin);
            }

            request.Content = body is null ? null : new StringContent(body);
            return await client.SendAsync(request, Cancel).WaitAsync(Guard, Cancel);
        }

        using var refused = await SendAsync(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", "https://app.example.com");
        using var negotiated = await SendAsync(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", "https://alias.example.com");
        var token = System.Text.Json.JsonElement.Parse(await negotiated.Content.ReadAsStringAsync(Cancel)).GetProperty("connectionToken").GetString()!;
        // A browser leaves Origin off a same-origin GET.
        using var opened = await SendAsync(HttpMethod.Get, $"/_blazor?id={token}", origin: null);
        var polling = SendAsync(HttpMethod.Get, $"/_blazor?id={token}", origin: null);
        using var foreign = await SendAsync(HttpMethod.Post, $"/_blazor?id={token}", "https://app.example.com", Handshake);
        using var sent = await SendAsync(HttpMethod.Post, $"/_blazor?id={token}", "https://alias.example.com", Handshake);
        using var answer = await polling;

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (refused.StatusCode, foreign.StatusCode));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK), (negotiated.StatusCode, opened.StatusCode, sent.StatusCode));
        Assert.StartsWith("{}", await answer.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST", "/_blazor/negotiate?negotiateVersion=1", "https://app.example.com", null, true)]
    [InlineData("POST", "/_BLAZOR/negotiate?negotiateVersion=1", "https://app.example.com", null, true)]
    [InlineData("POST", "/_blazor/negotiate?negotiateVersion=1", "null", null, true)]
    [InlineData("POST", "/_blazor/disconnect", "https://app.example.com", null, true)]
    [InlineData("DELETE", "/_blazor?id=x", "https://app.example.com", null, true)]
    [InlineData("GET", "/_blazor?id=x", "https://app.example.com", null, true)]
    // The origin says whose page it is; the fetch site only counts without one.
    [InlineData("POST", "/_blazor/negotiate?negotiateVersion=1", "https://app.example.com", "same-origin", true)]
    [InlineData("GET", "/_blazor?id=x", null, "cross-site", true)]
    [InlineData("GET", "/_blazor?id=x", null, "same-site", true)]
    [InlineData("GET", "/_blazor?id=x", null, "same-origin", false)]
    [InlineData("GET", "/_blazor?id=x", null, null, false)]
    [InlineData("POST", "/_blazor/disconnect", "https://alias.example.com", "same-origin", false)]
    public async Task Every_request_of_the_connection_says_whose_page_it_is(string method, string path, string? origin, string? fetchSite, bool refused)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = fixture.Address };
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        request.Headers.Host = "alias.example.com";
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        using var response = await client.SendAsync(request, Cancel).WaitAsync(Guard, Cancel);

        Assert.Equal(refused, response.StatusCode == HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("https", "https://alias.example.com", false)]
    [InlineData("https", "http://alias.example.com", true)]
    [InlineData("http", "http://alias.example.com", false)]
    // A proxy that doesn't say the browser used https.
    [InlineData("http", "https://alias.example.com", false)]
    [InlineData(null, "https://alias.example.com", false)]
    public async Task The_scheme_has_to_fit(string? scheme, string origin, bool refused)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = fixture.Address };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/_blazor/negotiate?negotiateVersion=1", UriKind.Relative));
        request.Headers.Host = "alias.example.com";
        request.Headers.Add("Origin", origin);
        if (scheme is not null)
        {
            request.Headers.Add("X-Forwarded-Proto", scheme);
        }

        using var response = await client.SendAsync(request, Cancel).WaitAsync(Guard, Cancel);

        Assert.Equal(refused ? HttpStatusCode.Forbidden : HttpStatusCode.OK, response.StatusCode);
    }

    private const string Handshake = "{\"protocol\":\"blazorpack\",\"version\":1}\u001e";

    /// <summary>Starts /admin/gate over a WebSocket from <paramref name="origin"/> and returns what the server renders, as text.</summary>
    private async Task<string> RunPageAsync(string host, string? origin, string cookie, string markers)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Host", host);
        socket.Options.SetRequestHeader("X-Forwarded-Proto", "https");
        socket.Options.SetRequestHeader("Cookie", cookie);
        if (origin is not null)
        {
            socket.Options.SetRequestHeader("Origin", origin);
        }

        await socket.ConnectAsync(new UriBuilder(new Uri(fixture.Address, "/_blazor")) { Scheme = "ws" }.Uri, Cancel).WaitAsync(Guard, Cancel);
        await socket.SendAsync(Encoding.UTF8.GetBytes(Handshake), WebSocketMessageType.Text, true, Cancel);
        await socket.SendAsync(StartCircuit($"https://{host}/", $"https://{host}/admin/gate", markers), WebSocketMessageType.Binary, true, Cancel);

        var seen = new StringBuilder();
        var buffer = new byte[64 * 1024];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        // The page's header (with its buttons) comes with an early batch or, once its data is read, a later one.
        while (!seen.ToString().Contains("Add app", StringComparison.Ordinal))
        {
            var received = await socket.ReceiveAsync(buffer, limit.Token);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            seen.Append(Encoding.Latin1.GetString(buffer, 0, received.Count));
        }

        return seen.ToString();
    }

    /// <summary>The hub message blazor.web.js starts a page with: [1, {}, "0", "StartCircuit", [baseUri, uri, components, state], []], length first.</summary>
    private static byte[] StartCircuit(string baseUri, string uri, string components)
    {
        var body = new List<byte> { 0x96, 0x01, 0x80 };
        void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            body.AddRange([0xdb, (byte)(bytes.Length >> 24), (byte)(bytes.Length >> 16), (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes]);
        }

        Text("0");
        Text("StartCircuit");
        body.Add(0x94);
        Text(baseUri);
        Text(uri);
        Text(components);
        Text(string.Empty);
        body.Add(0x90);
        var length = new List<byte>();
        for (var left = body.Count; ; left >>= 7)
        {
            length.Add((byte)(left > 0x7f ? (left & 0x7f) | 0x80 : left));
            if (left <= 0x7f)
            {
                return [.. length, .. body];
            }
        }
    }

    /// <summary>The page pieces ("markers") /admin/gate carries for the account behind <paramref name="cookie"/>, as the script sends them.</summary>
    private async Task<string> MarkersAsync(string cookie)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = fixture.Address };
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin/gate", UriKind.Relative));
        request.Headers.Host = "portal.example.com";
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Cookie", cookie);
        using var response = await client.SendAsync(request, Cancel);
        var markers = Marker().Matches(await response.Content.ReadAsStringAsync(Cancel)).Select(match => match.Groups[1].Value).ToList();
        Assert.NotEmpty(markers);
        return "[" + string.Join(",", markers) + "]";
    }

    /// <summary>Only an Admin's Organizr-compatible cookie.</summary>
    private async Task<string> OrganizrCookieAsync()
    {
        var (user, _) = await SignInAsync(GroupLevels.Admin);
        var sessionId = await fixture.Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Cancel));
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var keys = scope.ServiceProvider.GetRequiredService<CompatKeys>();
        var now = DateTimeOffset.UtcNow;
        var claims = new CompatTokenClaims(user.Id, user.Username, null, null, "Admin", GroupLevels.Admin, sessionId, now, now.AddDays(1));
        return $"{await keys.GetCookieNameAsync(Cancel)}={CompatToken.Create(claims, await keys.GetSigningKeyAsync(Cancel))}";
    }

    private async Task<(User User, string Cookie)> SignInAsync(int group)
    {
        var user = await fixture.Factory.AddUserAsync("origin-" + Guid.NewGuid().ToString("N")[..8], group);
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = fixture.Address };
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var session = SigninFixture.SetCookies(response).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal));
        return (user, SigninFixture.OverHttps(session));
    }

    [GeneratedRegex("<!--Blazor:(\\{\"type\":\"server\".*?\\})-->", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();
}
