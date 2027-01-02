using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Gate;

/// <summary>
/// A gate on real HTTP/1.1 and HTTP/2 connections, in front of an app that notes the address exactly as it arrived. The app
/// is a whole server (<c>root</c>), a folder on one (<c>books</c>), and both again under a path on HomePort's own host.
/// </summary>
public sealed class GatePathFixture : IAsyncLifetime
{
    private WebApplication _backend = null!;

    /// <summary>The addresses the app got, in order.</summary>
    public ConcurrentQueue<string> Got { get; } = new();

    /// <summary>The headers of the last request the app got.</summary>
    public Dictionary<string, string?[]> Headers { get; private set; } = [];

    public HomePortFactory Factory { get; private set; } = null!;

    public Uri Http1 { get; private set; } = null!;

    public Uri Http2 { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _backend = builder.Build();
        _backend.UseWebSockets();
        _backend.Run(async context =>
        {
            Headers = context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            Got.Enqueue(context.Features.Get<IHttpRequestFeature>()!.RawTarget);
            if (context.WebSockets.IsWebSocketRequest)
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "hello", context.RequestAborted);
            }
        });
        await _backend.StartAsync();
        var root = _backend.Urls.First().TrimEnd('/');

        Factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com"), (SharedCookie.Setting, SharedCookie.Domain)] };
        Factory.UseKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
        });
        Factory.StartServer();
        var addresses = Factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToList();
        (Http1, Http2) = (new Uri(addresses[0]), new Uri(addresses[1]));
        await Factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
            GatedApp App(string name, string backend, GateMode mode = GateMode.Open) =>
                new() { Host = name + ".example.com", BackendUrl = backend, AllowLocalBackend = true, Mode = mode, MinGroupId = GroupLevels.User };
            GatedApp Under(string prefix, string backend, bool strip)
            {
                var app = App("portal", backend);
                (app.PathPrefix, app.StripPathPrefix, app.SameOriginConfirmed) = (prefix, strip, true);
                return app;
            }

            var ruled = App("ruled", root, GateMode.Gate);
            ruled.PathRules = [new GatePathRule { Prefix = "/public", Access = GatePathAccess.Public }];
            var closed = App("closed", root);
            closed.PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn }];
            var some = App("some", root, GateMode.Paths);
            some.PathPrefixes = ["/admin"];
            db.GatedApps.AddRange(some, closed, App("root", root), App("books", root + "/books"), App("member", root + "/books", GateMode.Gate), ruled,
                Under("/strip", root, strip: true), Under("/keep", root, strip: false), Under("/folder", root + "/books", strip: true));
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _backend.StopAsync();
        await _backend.DisposeAsync();
    }
}

/// <summary>Which paths the gate passes on, and as what (docs/gate.md "The address the app gets").</summary>
public sealed class GatePathTests(GatePathFixture fixture) : IClassFixture<GatePathFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/a", false)]
    [InlineData("/a..b/c", false)]
    [InlineData("/..a/a../...", false)]
    [InlineData("/a%2Fb..%2Fc", false)]
    [InlineData("/100%", false)]
    [InlineData(null, false)]
    [InlineData("/..", true)]
    [InlineData("/a/../b", true)]
    [InlineData("/a/..%2Fb", true)]
    [InlineData("/%2e%2e%2fb", true)]
    [InlineData("/a%2F..%2Fb", true)]
    public void Only_a_whole_part_of_two_dots_climbs(string? path, bool climbs) => Assert.Equal(climbs, GatePaths.MayClimb(path));

    [Theory]
    [InlineData("books.example.com", "")]
    [InlineData("portal.example.com", "/folder")]
    [InlineData("portal.example.com", "/keep")]
    public async Task A_path_that_leads_out_of_the_apps_folder_never_reaches_the_app(string host, string prefix)
    {
        foreach (var http2 in new[] { false, true })
        {
            Assert.Equal((HttpStatusCode.BadRequest, null), await SendAsync(host, prefix + "/..%2Fadmin", http2));
            Assert.Equal((HttpStatusCode.BadRequest, null), await SendAsync(host, prefix + "/a%2f..%2f..%2fadmin?x=1", http2));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, prefix + "/a..b", http2)).Status);
        }

        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(host, prefix + "/..%2Fws"));
        Assert.Empty(fixture.Got);
    }

    [Theory]
    [InlineData("root.example.com", "")]
    [InlineData("portal.example.com", "/strip")]
    public async Task An_app_that_is_the_whole_server_gets_every_path(string host, string prefix) =>
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, prefix + "/files/..%2Fshared", http2: false)).Status);

    [Fact]
    public async Task The_check_and_the_simulator_refuse_what_the_gate_refuses()
    {
        var cookie = await SignInAsync();
        async Task<HttpStatusCode> CheckAsync(string host, string? page, string header = "X-Forwarded-Uri", string? query = null)
        {
            using var client = Client(http2: false);
            using var request = Request("portal.example.com", "/auth/check?" + (query ?? "app=" + host), http2: false, cookie);
            request.Headers.Add("X-Forwarded-For", "203.0.113.5");
            if (page is not null)
            {
                request.Headers.Add(header, page);
            }

            using var response = await client.SendAsync(request, Cancel);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await CheckAsync("member.example.com", "/a..b?next=/../x"));
        Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync("member.example.com", "/..%2Fadmin"));
        Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync("member.example.com", "/../admin", "X-Original-URI"));
        Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync("member.example.com", "/a#b"));
        Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync("member.example.com", "/a%00b"));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync("root.example.com", "/a#b"));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync("root.example.com", "/..%2Fadmin"));
        // A proxy that knows the app is a folder says so, also for an app HomePort only checks the group of.
        foreach (var query in new[] { "app=root.example.com", "group=4" })
        {
            Assert.Equal(HttpStatusCode.OK, await CheckAsync("", "/..%2Fadmin", query: query));
            Assert.Equal(HttpStatusCode.OK, await CheckAsync("", "/a..b", query: query + "&folder=1"));
            Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync("", "/..%2Fadmin", query: query + "&folder=1"));
            Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync("", "/a#b", query: query + "&folder=1"));
            Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync("", null, query: query + "&folder=1"));
        }

        Assert.Equal((HttpStatusCode.BadRequest, null), await SendAsync("member.example.com", "/..%2Fadmin", http2: false, cookie));
        Assert.Equal((HttpStatusCode.BadRequest, null), await SendAsync("member.example.com", "/..%2Fadmin", http2: false));

        var trial = GateSimulator.Try(fixture.Factory.Services.GetRequiredService<GateConfig>(), fixture.Factory.Services.GetRequiredService<UnknownHosts>(), [],
            new Uri("https://books.example.com/..%2Fadmin"), null, IPAddress.Parse("203.0.113.5"));
        Assert.Equal((false, "Refused (400): not a path of this app"), (trial!.Allowed, trial.Verdict));
    }

    [Theory]
    [InlineData("/api/queues/%2F/orders?columns=a%2Fb", "/api/queues/%2F/orders?columns=a%2Fb")]
    [InlineData("/@scope%2fname", "/@scope%2fname")]
    [InlineData("/a%2Fb/", "/a%2Fb/")]
    [InlineData("/%2F", "/%2F")]
    [InlineData("/a%252Fb", "/a%252Fb")]
    [InlineData("/a%252Fb%2Fc", "/a%252Fb%2Fc")]
    [InlineData("/a%20b;v=1/caf%C3%A9%2F%23%3F%25+x", "/a%20b;v=1/caf%C3%A9%2F%23%3F%25+x")]
    [InlineData("/x//y%2Fz", "/x//y%2Fz")]
    [InlineData("/x/../y/./z%2Fw", "/y/z%2Fw")]
    [InlineData("/x/%2e%2e/y%2Fz/..", "/")]
    [InlineData("/y%2Fz/x/..", "/y%2Fz/")]
    [InlineData("/plain/%7Euser", "/plain/~user")]
    public async Task An_encoded_slash_reaches_the_app_as_it_was_sent(string sent, string got)
    {
        foreach (var http2 in new[] { false, true })
        {
            foreach (var (host, prefix, start) in new[] { ("root", "", ""), ("books", "", "/books"), ("portal", "/strip", ""), ("portal", "/keep", "/keep"), ("portal", "/folder", "/books") })
            {
                if (prefix.Length == 0 || !sent.Contains("/x/", StringComparison.Ordinal))
                {
                    Assert.Equal((HttpStatusCode.OK, start + got), await SendAsync(host + ".example.com", prefix + sent, http2));
                }
            }
        }
    }

    [Fact]
    public async Task A_prefix_written_in_another_way_is_still_taken_off()
    {
        Assert.Equal((HttpStatusCode.OK, "/a%2Fb"), await SendAsync("portal.example.com", "/%73TRIP/a%2Fb", http2: false));
        Assert.Equal((HttpStatusCode.OK, "/a%2Fb"), await SendAsync("portal.example.com", "/x/../strip/a%2Fb", http2: true));
    }

    [Fact]
    public async Task A_websocket_keeps_its_encoded_slash()
    {
        using var http2 = Client(http2: true);

        Assert.Equal("/a%2Fws", await ConnectAsync("root.example.com", "/a%2Fws"));
        Assert.Equal("/a%2Fws", await ConnectAsync("root.example.com", "/a%2Fws", http2));
        Assert.Equal("/books/a%2Fws", await ConnectAsync("portal.example.com", "/folder/a%2Fws"));
    }

    [Fact]
    public async Task An_encoded_slash_opens_nothing_a_path_rule_closes()
    {
        var cookie = await SignInAsync();
        foreach (var http2 in new[] { false, true })
        {
            Assert.Equal((HttpStatusCode.OK, "/public/a"), await SendAsync("ruled.example.com", "/public/a", http2));
            Assert.Equal((HttpStatusCode.Unauthorized, null), await SendAsync("ruled.example.com", "/public/a%2Fb", http2));
            Assert.Equal((HttpStatusCode.Unauthorized, null), await SendAsync("ruled.example.com", "/public%2F..%2Fadmin", http2));
            Assert.Equal((HttpStatusCode.OK, "/public/a%2Fb"), await SendAsync("ruled.example.com", "/public/a%2Fb", http2, cookie));
        }
    }

    [Fact]
    public async Task A_path_servers_may_read_differently_needs_a_sign_in_where_some_paths_do()
    {
        var cookie = await SignInAsync();
        foreach (var http2 in new[] { false, true })
        {
            Assert.Equal((HttpStatusCode.OK, "/a%20b"), await SendAsync("some.example.com", "/a%20b", http2));
            foreach (var path in new[] { "/a%09b", "/a%2509b", "/a%2Fb" })
            {
                Assert.Equal((HttpStatusCode.Unauthorized, null), await SendAsync("some.example.com", path, http2));
                Assert.Equal((HttpStatusCode.OK, path), await SendAsync("some.example.com", path, http2, cookie));
            }
        }
    }

    /// <summary>
    /// An open app with only /admin closed, by a path rule (<c>closed</c>) and by "Sign-in only on some paths" (<c>some</c>):
    /// however /admin is written, the rules and the app see the same path.
    /// </summary>
    [Theory]
    [InlineData("/admin/users", "/admin/users")]
    [InlineData("/%61dmin/users", "/admin/users")]
    [InlineData("/ADMIN", "/ADMIN")]
    [InlineData("/aDm%49n", "/aDmIn")]
    [InlineData("/admin%2Fusers", "/admin%2Fusers")]
    [InlineData("/Admin%2fusers", "/Admin%2fusers")]
    [InlineData("/%2Fadmin", "/%2Fadmin")]
    [InlineData("/x%2F..%2Fadmin", "/x%2F..%2Fadmin")]
    [InlineData("/x/../admin", "/admin")]
    [InlineData("/x/./%2E%2e/admin", "/admin")]
    [InlineData("/x/..%5Cadmin", "/x/..%5Cadmin")]
    [InlineData("/%5cadmin", "/%5Cadmin")]
    [InlineData("/x%5C..%2fADMIN", "/x%5C..%2fADMIN")]
    [InlineData("/%2561dmin", "/%2561dmin")]
    [InlineData("/x/%252e%252E/admin", "/x/%252e%252E/admin")]
    [InlineData("/x%252F..%252Fadmin", "/x%252F..%252Fadmin")]
    [InlineData("/%255Cadmin", "/%255Cadmin")]
    [InlineData("//admin", "//admin")]
    [InlineData("/x;/../admin;v=1", "/admin;v=1")]
    [InlineData("/admin%20", "/admin%20")]
    [InlineData("/admin.", "/admin.")]
    public async Task Another_spelling_of_a_closed_path_needs_the_same_sign_in(string sent, string got)
    {
        var cookie = await SignInAsync();
        using var http2 = Client(http2: true);
        foreach (var host in new[] { "closed.example.com", "some.example.com" })
        {
            foreach (var overHttp2 in new[] { false, true })
            {
                Assert.Equal((HttpStatusCode.Unauthorized, null), await SendAsync(host, sent, overHttp2));
                Assert.Equal((HttpStatusCode.OK, got), await SendAsync(host, sent, overHttp2, cookie));
            }

            foreach (var client in new[] { null, http2 })
            {
                Assert.Equal(HttpStatusCode.Unauthorized, await RefusedAsync(host, sent, client));
                Assert.Empty(fixture.Got);
                Assert.Equal(got, await ConnectAsync(host, sent, client, cookie));
            }
        }
    }

    /// <summary>
    /// A closed app with only /public open. Every row is still under /public when it gets to the gate, so it's the way it's
    /// written that asks for a sign-in; the app then gets it as it was sent.
    /// </summary>
    [Theory]
    [InlineData("/PUBLIC/a")]
    [InlineData("/public/a%2Fb")]
    [InlineData("/public/..%2Fadmin")]
    [InlineData("/public/a%252Fb")]
    [InlineData("/public/..%5Cadmin")]
    [InlineData("/public/%252e%252e/admin")]
    [InlineData("/public/..;/admin")]
    [InlineData("/public/a;b=c")]
    [InlineData("/public//admin")]
    [InlineData("/public/a.")]
    [InlineData("/public/a%20")]
    [InlineData("/public/a%09b")]
    public async Task Another_spelling_of_an_open_path_opens_nothing(string sent)
    {
        const string Host = "ruled.example.com";
        var cookie = await SignInAsync();
        using var http2 = Client(http2: true);
        foreach (var client in new[] { null, http2 })
        {
            Assert.Equal((HttpStatusCode.Unauthorized, null), await SendAsync(Host, sent, http2: client is not null));
            Assert.Equal(HttpStatusCode.Unauthorized, await RefusedAsync(Host, sent, client));
            Assert.Empty(fixture.Got);
            Assert.Equal((HttpStatusCode.OK, sent), await SendAsync(Host, sent, http2: client is not null, cookie));
            Assert.Equal(sent, await ConnectAsync(Host, sent, client, cookie));
        }
    }

    /// <summary>What the two tests above lean on: a guest gets the open part of the same apps, so a refusal there comes from the path.</summary>
    [Theory]
    [InlineData("closed.example.com", "/administrator")]
    [InlineData("closed.example.com", "/x/admin")]
    [InlineData("some.example.com", "/administrator")]
    [InlineData("some.example.com", "/x/admin")]
    [InlineData("ruled.example.com", "/public/a")]
    public async Task A_guest_reaches_the_open_part_of_an_app_with_rules(string host, string path)
    {
        using var http2 = Client(http2: true);
        foreach (var client in new[] { null, http2 })
        {
            Assert.Equal((HttpStatusCode.OK, path), await SendAsync(host, path, http2: client is not null));
            Assert.Equal(path, await ConnectAsync(host, path, client));
        }
    }

    private HttpClient Client(bool http2) =>
        new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = http2 ? fixture.Http2 : fixture.Http1 };

    private HttpRequestMessage Request(string host, string target, bool http2, string? cookie)
    {
        // As written: .NET would tidy the path up first.
        var url = new Uri((http2 ? fixture.Http2 : fixture.Http1).GetLeftPart(UriPartial.Authority) + target, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = http2 ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return request;
    }

    /// <summary>The answer, and the address the app got (null when it got nothing).</summary>
    private async Task<(HttpStatusCode Status, string? Got)> SendAsync(string host, string target, bool http2, string? cookie = null)
    {
        fixture.Got.Clear();
        using var client = Client(http2);
        using var request = Request(host, target, http2, cookie);
        using var response = await client.SendAsync(request, Cancel);
        return (response.StatusCode, fixture.Got.TryDequeue(out var got) ? got : null);
    }

    /// <summary>The address the app got for a WebSocket.</summary>
    private async Task<string?> ConnectAsync(string host, string target, HttpClient? http2 = null, string? cookie = null)
    {
        fixture.Got.Clear();
        using var socket = Socket(host, http2, cookie);
        await socket.ConnectAsync(SocketUrl(target, http2), http2, Cancel);
        await socket.ReceiveAsync(new byte[10], Cancel);
        Assert.Equal("hello", socket.CloseStatusDescription);
        return fixture.Got.TryDequeue(out var got) ? got : null;
    }

    /// <summary>The status a guest's WebSocket is refused with.</summary>
    private async Task<HttpStatusCode> RefusedAsync(string host, string target, HttpClient? http2)
    {
        fixture.Got.Clear();
        using var socket = Socket(host, http2, cookie: null);
        socket.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(SocketUrl(target, http2), http2, Cancel));
        return socket.HttpStatusCode;
    }

    private static ClientWebSocket Socket(string host, HttpClient? http2, string? cookie)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Host", host);
        socket.Options.SetRequestHeader("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            socket.Options.SetRequestHeader("Cookie", cookie);
        }

        if (http2 is not null)
        {
            (socket.Options.HttpVersion, socket.Options.HttpVersionPolicy) = (HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact);
        }

        return socket;
    }

    // As written: .NET would tidy the path up first.
    private Uri SocketUrl(string target, HttpClient? http2) =>
        new($"ws://{(http2 is null ? fixture.Http1 : fixture.Http2).Authority}{target}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });

    private async Task<string> SignInAsync()
    {
        var user = await fixture.Factory.AddUserAsync("paths-" + Guid.NewGuid().ToString("N"), GroupLevels.User);
        using var client = Client(http2: false);
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        return SigninFixture.OverHttps(SigninFixture.SetCookies(response).Select(c => c.Split(';')[0])
            .Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
    }
}
