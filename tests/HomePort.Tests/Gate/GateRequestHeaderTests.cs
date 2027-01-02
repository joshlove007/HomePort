using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>The request headers only the gate fills in (<see cref="GateRequestHeaders"/>), as they arrive at the app.</summary>
public sealed class GateRequestHeaderTests(GatePathFixture fixture) : IClassFixture<GatePathFixture>
{
    private static readonly string[] Dropped =
    [
        "X-Original-URL", "x-original-uri", "X-Original-Path", "X-Original-Query", "X-Original-Method", "X-Original-Host", "X-Rewrite-URL", "X-Rewrite-Uri",
        "X-Forwarded-Uri", "X-Forwarded-Path", "X-Forwarded-Method", "X-Forwarded-Port", "X-Forwarded-Server", "X-Forwarded", "X-Envoy-Original-Path",
        "X-Replaced-Path", "X-Request-URI", "X-Request-URL", "X-Request-Path", "X-WAWS-Unencoded-URL", "X-Script-Name", "Script-Name", "X-Ingress-Path",
        "X_Original_URL", "X-Rewrite_URL", "SCRIPT_NAME", "Forwarded", "X-Real-IP", "Remote-User",
    ];

    private static readonly string[] Kept = ["X-HTTP-Method-Override", "X-HTTP-Method", "X-Method-Override", "X-Request-Id", "X-Api-Key"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("root.example.com", "/a", null, false)]
    [InlineData("some.example.com", "/a", null, false)]
    [InlineData("ruled.example.com", "/public/a", null, false)]
    [InlineData("member.example.com", "/a", null, true)]
    [InlineData("portal.example.com", "/strip/a", "/strip", false)]
    [InlineData("portal.example.com", "/keep/a", "/keep", false)]
    [InlineData("lan.example.com", "/a", null, false)]
    [InlineData("lanonly.example.com", "/a", null, false)]
    public async Task Only_the_gates_own_copy_reaches_the_app(string host, string path, string? prefix, bool signedIn)
    {
        await AddAsync("lan", app => (app.Mode, app.LanCidrs) = (GateMode.Lan, ["192.168.7.0/24"]));
        await AddAsync("lanonly", app => (app.Mode, app.LanCidrs) = (GateMode.LanOnly, ["192.168.7.0/24"]));
        var user = signedIn ? await fixture.Factory.AddUserAsync("headers-" + Guid.NewGuid().ToString("N"), GroupLevels.User) : null;
        var cookie = user is null ? null : await CookieAsync(user.Id);
        foreach (var http2 in new[] { false, true })
        {
            using var client = Client();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Server(http2), path))
            {
                Version = http2 ? HttpVersion.Version20 : HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            foreach (var (name, value) in Sent(host, cookie))
            {
                Assert.True(request.Headers.TryAddWithoutValidation(name, value));
            }

            fixture.Headers.Clear();
            using var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Check(host, prefix, user?.Username);

            using var socket = new ClientWebSocket();
            (socket.Options.HttpVersion, socket.Options.HttpVersionPolicy) = (request.Version, request.VersionPolicy);
            foreach (var (name, value) in Sent(host, cookie))
            {
                socket.Options.SetRequestHeader(name, value);
            }

            fixture.Headers.Clear();
            await socket.ConnectAsync(new UriBuilder(new Uri(Server(http2), path)) { Scheme = "ws" }.Uri, client, Cancel);
            Check(host, prefix, user?.Username);
        }
    }

    [Fact]
    public async Task Repeated_headers_and_ones_named_in_connection_make_no_difference()
    {
        fixture.Headers.Clear();
        var answer = await RawAsync("""
            GET /strip/a HTTP/1.1
            Host: portal.example.com
            X-Forwarded-Proto: https
            X-Original-URL: /one
            X-ORIGINAL-URL: /two
            X-Rewrite-Url: /one
            x-rewrite-url: /two
            X-Forwarded-Prefix: /one
            x-forwarded-prefix: /two
            X-Forwarded-Host: one.example.com
            x-forwarded-host: two.example.com
            Connection: close, X-Original-URL, X-Forwarded-For, X-Forwarded-Host, X-Forwarded-Prefix, X-Real-IP
            """);

        Assert.StartsWith("HTTP/1.1 200", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Original-URL", fixture.Headers);
        Assert.DoesNotContain("X-Rewrite-URL", fixture.Headers);
        Assert.Equal(["/strip"], fixture.Headers["X-Forwarded-Prefix"]);
        Assert.Equal(["portal.example.com"], fixture.Headers["X-Forwarded-Host"]);
        Assert.Single(fixture.Headers["X-Forwarded-For"]);
        Assert.Single(fixture.Headers["X-Real-IP"]);
    }

    [Fact]
    public async Task A_saved_rule_for_such_a_header_does_nothing_and_the_others_still_work()
    {
        static GateHeaderRule Rule(string name, string value) => new() { Direction = GateHeaderDirection.Request, Action = GateHeaderAction.Set, Name = name, Value = value };
        await AddAsync("rules", app => app.HeaderRules = [Rule("X-Rewrite-URL", "/rule"), Rule("X-Request-URI", "/rule"), Rule("X-Script-Name", "/base"), Rule("X-Mine", "yes")]);
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Server(http2: false), "/a"));
        foreach (var (name, value) in Sent("rules.example.com", cookie: null))
        {
            Assert.True(request.Headers.TryAddWithoutValidation(name, value));
        }

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("X-Rewrite-URL", fixture.Headers);
        Assert.DoesNotContain("X-Request-URI", fixture.Headers);
        Assert.Equal(["/base"], fixture.Headers["X-Script-Name"]);
        Assert.Equal(["yes"], fixture.Headers["X-Mine"]);
    }

    private static IEnumerable<(string Name, string Value)> Sent(string host, string? cookie) =>
    [
        ("Host", host), ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", "sent.example.com"), ("X-Forwarded-Prefix", "/sent"), ("X-Forwarded-For", "192.168.7.5"),
        .. Dropped.Concat(Kept).Select(name => (name, "/sent")),
        .. cookie is null ? Array.Empty<(string, string)>() : [("Cookie", cookie)],
    ];

    private void Check(string host, string? prefix, string? user)
    {
        var got = fixture.Headers;
        foreach (var name in Dropped.Except(["X-Real-IP", "Remote-User"]))
        {
            Assert.DoesNotContain(name, got);
        }

        foreach (var name in Kept)
        {
            Assert.Equal(["/sent"], got[name]);
        }

        Assert.Equal([host], got["X-Forwarded-Host"]);
        Assert.Equal(["https"], got["X-Forwarded-Proto"]);
        Assert.Equal(prefix is null ? null : [prefix], got.GetValueOrDefault("X-Forwarded-Prefix"));
        Assert.Equal(["192.168.7.5"], got["X-Real-IP"]);
        Assert.Equal(["192.168.7.5"], got["X-Forwarded-For"]);
        Assert.Equal(user is null ? null : [user], got.GetValueOrDefault("Remote-User"));
    }

    private Uri Server(bool http2) => http2 ? fixture.Http2 : fixture.Http1;

    private static HttpClient Client() => new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });

    private async Task AddAsync(string name, Action<GatedApp> change)
    {
        await fixture.Factory.UpdateAsync(async db =>
        {
            if (!db.GatedApps.Any(app => app.Host == name + ".example.com"))
            {
                var app = new GatedApp
                {
                    Host = name + ".example.com", BackendUrl = db.GatedApps.Single(other => other.Host == "root.example.com").BackendUrl,
                    AllowLocalBackend = true, Mode = GateMode.Open, MinGroupId = GroupLevels.User,
                };
                change(app);
                db.GatedApps.Add(app);
                await db.SaveChangesAsync(Cancel);
            }
        });
        await fixture.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    private async Task<string> CookieAsync(int user)
    {
        using var client = Client();
        using var response = await client.GetAsync(new Uri(fixture.Http1, $"/test/signin?user={user}"), Cancel);
        return SigninFixture.OverHttps(SigninFixture.SetCookies(response).Select(c => c.Split(';')[0])
            .Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
    }

    private async Task<string> RawAsync(string head)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, fixture.Http1.Port, Cancel);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ReplaceLineEndings("\r\n") + "\r\n\r\n"), Cancel);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(Cancel);
    }
}
