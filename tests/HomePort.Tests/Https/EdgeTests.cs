using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Tests.Certificates;
using HomePort.Tests.Gate;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Address;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.Certificates;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Https;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Https;

/// <summary>
/// HomePort's own https over real connections on 127.0.0.1, next to its http port on two addresses, as ASPNETCORE_URLS sets
/// them for a container with an address of its own (docs/https.md).
/// </summary>
public sealed partial class EdgeTests : IAsyncLifetime
{
    private const string Portal = "portal.example.com";
    private const string App = "app.example.com";

    // Only turns a hang into a failure.
    private static readonly TimeSpan Guard = TimeSpan.FromMinutes(1);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> GivenOut = new();

    private readonly MadeCertificates _made = new();
    private readonly BackgroundRoundTests.FailingReads _noCertificates = new("a time-out") { Only = CertificateSettings.Section };
    private readonly BackgroundRoundTests.FailingReads _noSettings = new("a time-out") { Only = HttpsSettings.Section };
    private readonly HomePortFactory _factory;
    private readonly int _https = FreePort();
    private readonly int _redirect = FreePort();

    public EdgeTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                services.AddSingleton(new CertificateRoots([_made.Root]));
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(_noCertificates, _noSettings));
            },
            Settings =
            [
                ("environment", "Production"), ("urls", "http://127.0.0.1:0;http://127.0.0.2:0"), ("HomePort:PublicUrl", "https://" + Portal),
                ("HomePort:TrustedProxyNetworks:0", "10.250.80.1/32"), ("HomePort:UnknownHosts", "Allow"), ("HomePort:GateAccessLog", "true"),
            ],
        };
        _factory.UseKestrel();
        _factory.StartServer();
        Networks.Read = () => new NetworkFacts(
            [(IPAddress.Loopback, IPNetwork.Parse("127.0.0.0/8")), (IPAddress.Parse("192.168.1.10"), IPNetwork.Parse("192.168.1.0/24"))],
            [IPAddress.Parse("192.168.1.1")], Container: false);
        Networks.Refresh();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private EdgeListeners Listeners => _factory.Services.GetRequiredService<EdgeListeners>();

    private HostNetworks Networks => _factory.Services.GetRequiredService<HostNetworks>();

    private List<Uri> HttpPorts => [.. _factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
        .Select(address => new Uri(address)).Where(address => address.Port != _https && address.Port != _redirect)];

    /// <summary>The first look at the saved settings, which would otherwise undo what a test sets without saving it.</summary>
    public async ValueTask InitializeAsync() => await _factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        _made.Dispose();
    }

    [Fact]
    public async Task Off_by_default_then_it_answers_next_to_http_and_closes_again()
    {
        Assert.Equal((HttpsState.Off, EdgeStatus.Closed), (Listeners.Settings.State, Listeners.Status));
        await HttpWorksAsync();
        var leaf = await AddCertificateAsync("wildcard", "*.example.com");

        for (var round = 0; round < 2; round++)
        {
            await SetAsync(HttpsState.Testing);
            await UntilAsync(status => status is { Https: true, Redirect: true, Problem: null });
            using (var client = Client(out var seen))
            using (var page = await client.SendAsync(Get(Portal, "/signin"), Ct))
            {
                Assert.Equal((HttpStatusCode.OK, HttpVersion.Version20), (page.StatusCode, page.Version));
                Assert.Equal(leaf, seen());
                Assert.False(page.Headers.Contains("Strict-Transport-Security"));
            }

            // The browser isn't told to insist on https, as it is behind a proxy with https.
            using (var plain = new HttpClient())
            using (var proxied = new HttpRequestMessage(HttpMethod.Get, new Uri(HttpPorts[0], "/healthz")))
            {
                proxied.Headers.Host = Portal;
                proxied.Headers.Add(HomePortFactory.RemoteAddressHeader, "10.250.80.1");
                proxied.Headers.Add("X-Forwarded-Proto", "https");
                proxied.Headers.Add("X-Forwarded-For", "203.0.113.7");
                using var answer = await plain.SendAsync(proxied, Ct);
                Assert.True(answer.Headers.Contains("Strict-Transport-Security"));
            }

            // The proxy's way still works, on both addresses.
            await HttpWorksAsync();
            Assert.Equal(2, HttpPorts.Count);

            await SetAsync(HttpsState.Off);
            await UntilAsync(status => status == EdgeStatus.Closed);
            Assert.False(await OpensAsync(_https));
            Assert.False(await OpensAsync(_redirect));
            await HttpWorksAsync();
        }
    }

    [Fact]
    public async Task Only_its_own_names_get_an_answer_and_nobody_is_believed_about_who_they_are()
    {
        await StartAsync();
        using var client = Client(out _);
        async Task<HttpStatusCode> StatusAsync(HttpRequestMessage request)
        {
            using (request)
            using (var response = await client.SendAsync(request, Ct))
            {
                return response.StatusCode;
            }
        }

        // A name nobody gave HomePort: no certificate, also with UnknownHosts on. By Host on a good connection: a 404.
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => StatusAsync(Get("other.example.net", "/signin")));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => StatusAsync(Get("localhost", "/signin")));
        foreach (var host in new[] { "other.example.net", "localhost", "127.0.0.1", "192.168.1.10", "-" })
        {
            Assert.Equal(HttpStatusCode.NotFound, await StatusOnPortalsConnectionAsync(host));
        }

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(Get(Portal, "/signin", version: HttpVersion.Version11)));

        var visitors = _factory.Services.GetRequiredService<SeenVisitors>();
        foreach (var (peer, client2, why) in new (string, string?, UnknownPeer?)[]
        {
            ("203.0.113.7", "203.0.113.7", null), ("192.168.1.50", null, UnknownPeer.UnlistedProxy),
            ("192.168.1.1", null, UnknownPeer.Gateway), ("10.250.80.1", null, UnknownPeer.TrustedProxy),
        })
        {
            using var forged = Get(Portal, "/signin", peer: peer);
            forged.Headers.Add("X-Forwarded-For", "192.168.1.77");
            forged.Headers.Add("X_Forwarded_For", "192.168.1.77");
            forged.Headers.Add("X-Forwarded-Proto", "http");
            forged.Headers.Add("Forwarded", "for=192.168.1.77");
            forged.Headers.Add("X-Real-IP", "192.168.1.77");
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(forged));
            var latest = visitors.Latest().Select(seen => seen.Visitor).First(seen => seen.Peer == peer);
            Assert.Equal((VisitorDoor.Https, client2, why), (latest.Door, latest.Address, latest.Why));
        }

        Assert.DoesNotContain(visitors.Latest(), seen => seen.Visitor.Address == "192.168.1.77");

        // Plain http there doesn't send anyone anywhere yet.
        using var plain = new HttpClient();
        foreach (var (host, status) in new[] { (Portal, HttpStatusCode.ServiceUnavailable), ("other.example.net", HttpStatusCode.NotFound) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_redirect}/signin");
            request.Headers.Host = host;
            using var response = await plain.SendAsync(request, Ct);
            Assert.Equal((status, false), (response.StatusCode, response.Headers.Contains("Location")));
        }
    }

    [Fact]
    public async Task The_servers_own_address_shows_homeports_pages_to_people_at_home_only()
    {
        await StartAsync();
        using var client = Client(out _);
        foreach (var (peer, status) in new[]
        {
            ("192.168.1.50", HttpStatusCode.OK), ("203.0.113.7", HttpStatusCode.NotFound), ("192.168.1.1", HttpStatusCode.NotFound), ("10.250.80.1", HttpStatusCode.NotFound),
        })
        {
            using var request = Get(Portal, "/signin", host: "192.168.1.10", peer: peer);
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(status, response.StatusCode);
        }

        // It stays at that address, also when it sends someone to sign in.
        using var admin = Get(Portal, "/admin", host: "192.168.1.10", peer: "192.168.1.50");
        using var redirected = await client.SendAsync(admin, Ct);
        Assert.Equal(HttpStatusCode.Found, redirected.StatusCode);
        var to = new Uri(new Uri("https://192.168.1.10"), redirected.Headers.Location!);
        Assert.Equal("192.168.1.10", to.Host);

        // Without a name, someone on this machine gets a certificate made up for the address.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _https, Ct);
        X509Certificate2? shown = null;
        await using var tls = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) =>
        {
            shown = X509CertificateLoader.LoadCertificate(certificate!.GetRawCertData());
            return shown.HasPrivateKey is false;
        });
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = string.Empty }, Ct);
        using (shown)
        {
            Assert.Equal(shown!.SubjectName.RawData, shown.IssuerName.RawData);
        }
    }

    [Fact]
    public async Task Apps_work_through_it_with_websockets_and_hear_the_real_visitor()
    {
        await using var backend = await StreamingBackend.StartAsync();
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true, LanNetworks = ["192.168.1.0/24"] }, Ct);
            db.GatedApps.Add(new GatedApp { Host = App, BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Lan, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await StartAsync();

        using var invoker = Invoker(null);
        using (var socket = new ClientWebSocket())
        {
            socket.Options.SetRequestHeader("Host", App);
            socket.Options.SetRequestHeader("Origin", "https://" + App);
            socket.Options.SetRequestHeader(HomePortFactory.RemoteAddressHeader, "192.168.1.50");
            await socket.ConnectAsync(new Uri($"wss://{App}/ws?id=edge"), invoker, Ct).WaitAsync(Guard, Ct);
            await socket.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Text, true, Ct);
            var buffer = new byte[100];
            var got = await socket.ReceiveAsync(buffer, Ct).WaitAsync(Guard, Ct);
            Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, got.Count));
        }

        // Let in as at home above; not from the internet, nor when the router stands in for them, whatever they claim.
        using var client = Client(out _);
        foreach (var (peer, status) in new[]
        {
            ("192.168.1.50", HttpStatusCode.NotFound), ("203.0.113.7", HttpStatusCode.Unauthorized), ("192.168.1.1", HttpStatusCode.Unauthorized),
        })
        {
            using var request = Get(App, "/nothing-here", peer: peer);
            if (peer != "192.168.1.50")
            {
                request.Headers.Add("X-Forwarded-For", "192.168.1.50");
            }

            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(status, response.StatusCode);
        }
    }

    [Fact]
    public async Task An_international_name_finds_its_certificate()
    {
        // .NET hands over the name with its accents, while HomePort's names are in ASCII.
        const string name = "xn--bcher-kva.example.net";
        await using var backend = await GateBackend.StartAsync();
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = name, BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        var own = await AddCertificateAsync("own", name);
        await StartAsync();
        Assert.Equal(own, await ShownAsync(name));

        using var client = Client(out _);
        using var answer = await client.SendAsync(Get(name, "/from/the/app"), Ct);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("/from/the/app", await answer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => ShownAsync("xn--mnchen-3ya.example.net"));

        await SetAsync(HttpsState.On);
        await UntilAsync(status => status is { Https: true, Redirect: true });
        Assert.Equal((HttpStatusCode.TemporaryRedirect, $"https://{name}/x"), await PlainAsync(name, "/x"));
    }

    private const int Reset = 3;
    private const int GoAway = 7;

    [Fact]
    public async Task An_unreadable_host_name_is_answered_and_the_connection_goes_on()
    {
        await AddCertificateAsync("wildcard", "*.example.com");
        await StartAsync();
        string[] hosts = [Portal, "xn--a.example.com", "xn--.example.com:443", Portal];
        int[] expected = [200, 400, 400, 200];

        // HttpClient opens a connection for each name, so by hand: what's noted about one request mustn't stay for the next.
        using (var http1 = await ConnectAsync(SslApplicationProtocol.Http11))
        {
            using var reader = new StreamReader(http1, Encoding.ASCII);
            foreach (var (host, status) in hosts.Zip(expected))
            {
                await http1.WriteAsync(Encoding.ASCII.GetBytes($"HEAD /healthz HTTP/1.1\r\nHost: {host}\r\n\r\n"), Ct);
                Assert.StartsWith($"HTTP/1.1 {status} ", await reader.ReadLineAsync(Ct), StringComparison.Ordinal);
                while (await reader.ReadLineAsync(Ct) is { Length: > 0 })
                {
                }
            }
        }

        byte stream = 1;
        var http2 = await ConnectAsync(SslApplicationProtocol.Http2);
        foreach (var (host, status) in hosts.Zip(expected))
        {
            Assert.Equal((host, status), (host, await AskAsync(Text(0x01, host))));
        }

        // Other things that aren't a proper name. Kestrel resets some of these itself (a negative
        // number here), and the whole connection for two :authority. A Host beside :authority doesn't count.
        var broken = Text(0x01, "xn--a.example.com");
        foreach (var (other, statuses) in new (byte[] Host, int[] Statuses)[]
        {
            ([], [404]), (Text(0x01, ""), [404]), (AsHost(broken), [400]), (Text(0x01, "xn--" + new string('a', 90)), [400]), ([.. Text(0x01, Portal), .. AsHost(broken)], [200]),
            ([.. Text(0x01, Portal), .. Text(0x01, Portal)], [400, -Reset, -GoAway]), ([.. AsHost(Text(0x01, Portal)), .. AsHost(Text(0x01, Portal))], [400, -Reset]),
            (Text(0x01, "a b"), [400, -Reset]), (Text(0x01, "[::1"), [400, -Reset]), (Text(0x01, "a:b:c"), [400, -Reset]), (Text(0x01, "%zz"), [400, -Reset]), (Text(0x01, "a:99999999"), [400, 404]),
        })
        {
            await http2.DisposeAsync();
            (http2, stream) = (await ConnectAsync(SslApplicationProtocol.Http2), 1);
            Assert.Contains(await AskAsync(other), statuses);
        }

        await http2.DisposeAsync();

        // The same value as a Host header, number 38 in the static table.
        static byte[] AsHost(byte[] authority) => [0x0F, 38 - 15, .. authority[1..]];

        // A name from the static table and a plain text value.
        static byte[] Text(byte name, string value) => [name, (byte)value.Length, .. Encoding.ASCII.GetBytes(value)];

        async Task<int> AskAsync(byte[] host)
        {
            // HEADERS: GET, https and the path, then the host.
            byte[] headers = [0x82, 0x87, .. Text(0x04, "/signin"), .. host];
            await http2.WriteAsync((byte[])[0, 0, (byte)headers.Length, 1, 5, 0, 0, 0, stream, .. headers], Ct);
            var status = await StatusAsync(http2, stream);
            stream += 2;
            return status;
        }

        async Task<SslStream> ConnectAsync(SslApplicationProtocol protocol)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, _https, Ct);
            var tls = new SslStream(new NetworkStream(socket, ownsSocket: true), false, (_, certificate, _, _) => certificate is not null);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Portal, ApplicationProtocols = [protocol] }, Ct);
            if (protocol == SslApplicationProtocol.Http2)
            {
                // The greeting, and SETTINGS without any.
                await tls.WriteAsync((byte[])[.. "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8, 0, 0, 0, 4, 0, 0, 0, 0, 0], Ct);
            }

            return tls;
        }

        // The status is first in the answer's HEADERS, and 200 and 400 are in the static table.
        static async Task<int> StatusAsync(SslStream connection, byte stream)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(Guard);
            var frame = new byte[9];
            while (true)
            {
                await connection.ReadExactlyAsync(frame, limit.Token);
                var payload = new byte[(frame[0] << 16) | (frame[1] << 8) | frame[2]];
                await connection.ReadExactlyAsync(payload, limit.Token);
                if (frame[3] == GoAway || (frame[8] == stream && frame[3] is 1 or Reset))
                {
                    return frame[3] == 1 ? payload[0] switch { 0x88 => 200, 0x8C => 400, 0x8D => 404, var other => other } : -frame[3];
                }
            }
        }
    }

    [Fact]
    public async Task A_renewed_certificate_is_used_without_a_restart()
    {
        var first = await AddCertificateAsync("wildcard", "*.example.com");
        await StartAsync();
        Assert.Equal(first, await ShownAsync(Portal));

        var second = await AddCertificateAsync("wildcard", "*.example.com");
        var until = Environment.TickCount64 + (long)Guard.TotalMilliseconds;
        while (await ShownAsync(Portal) != second)
        {
            Assert.True(Environment.TickCount64 < until, "The old certificate is still used.");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task A_certificate_is_in_use_while_https_listens_and_the_last_one_stays_while_its_the_way_in()
    {
        await AddCertificateAsync("wildcard", "*.example.com");
        await AddCertificateAsync("elsewhere", "other.example.net");
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        async Task<T> CallAsync<T>(Func<AdminCall, Task<T>> action)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return await action(Confirmed.Page(scope.ServiceProvider, admin));
        }

        var token = await CallAsync(async call => (await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest("certificates", 30, [AgentScopes.CertificatesRead]), Ct)).Created!.Token);
        async Task<string> InUseAsync()
        {
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(HttpPorts[0], "/api/admin/v1/certificates"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, Ct);
            var list = JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("certificates").EnumerateArray();
            return string.Join(',', list.Where(one => one.GetProperty("inUse").GetBoolean()).Select(one => one.GetProperty("id").GetString()));
        }

        async Task<string?> RemoveAsync(string id) => await CallAsync(async call =>
        {
            var seen = (await call.Services.GetRequiredService<SettingsStore>().GetAsync<CertificateSettings>(CertificateSettings.Section, Ct)).Find(id)!.Version();
            return (await AdminWrite.RunAsync(call.Db, () => CertificatesAdmin.RemoveAsync(call, id, seen, null, Ct), Ct))?.Code;
        });

        Assert.Equal(string.Empty, await InUseAsync());
        await StartAsync();
        Assert.Equal("wildcard", await InUseAsync());

        Assert.Null(await RemoveAsync("elsewhere"));
        await SetAsync(HttpsState.On);
        Assert.Equal("certificates.last-one", await RemoveAsync("wildcard"));
        await SetAsync(HttpsState.Off);
        await UntilAsync(status => status == EdgeStatus.Closed);
        Assert.Equal(string.Empty, await InUseAsync());
        Assert.Null(await RemoveAsync("wildcard"));
    }

    [Fact]
    public async Task A_port_that_is_taken_is_reported_and_tried_again_and_http_carries_on()
    {
        var other = new TcpListener(IPAddress.Loopback, _https) { ExclusiveAddressUse = true };
        other.Start();
        try
        {
            await SetAsync(HttpsState.Testing);
            await UntilAsync(status => status is { Https: false, Redirect: true, Problem: not null });
            Assert.Contains(_https.ToString(System.Globalization.CultureInfo.InvariantCulture), Listeners.Status.Problem!, StringComparison.Ordinal);
            await HttpWorksAsync();
        }
        finally
        {
            other.Dispose();
        }

        await SetAsync(HttpsState.Testing);
        await UntilAsync(status => status is { Https: true, Redirect: true, Problem: null });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Too_many_connections_or_requests_are_turned_away(bool unknown)
    {
        await StartAsync();
        var limits = _factory.Services.GetRequiredService<EdgeLimits>();
        var before = limits.OpenNow;
        // Someone on this machine is a visitor HomePort doesn't know.
        limits.Limits = (PerAddress: 500, Total: unknown ? 500 : before + 1, ForUnknown: unknown ? before + 1 : 500, ForHome: 0);
        using (var one = Client(out _))
        {
            using var fine = await one.SendAsync(Get(Portal, "/healthz"), Ct);
            Assert.Equal(HttpStatusCode.OK, fine.StatusCode);
            using var two = Client(out _);
            await TurnedAwayAsync(() => two.SendAsync(Get(Portal, "/healthz"), Ct));
        }

        var until = Environment.TickCount64 + (long)Guard.TotalMilliseconds;
        while (limits.OpenNow > before)
        {
            Assert.True(Environment.TickCount64 < until, "Closed connections still count.");
            await Task.Delay(50, Ct);
        }

        var time = new Stopped();
        var edge = new EdgeConnection(false, time);
        Assert.All(Enumerable.Range(0, EdgeConnection.Burst), _ => Assert.True(edge.TakeRequest()));
        Assert.False(edge.TakeRequest());
        time.Now += time.TimestampFrequency;
        Assert.All(Enumerable.Range(0, EdgeConnection.PerSecond), _ => Assert.True(edge.TakeRequest()));
        Assert.False(edge.TakeRequest());
    }

    [Fact]
    public async Task On_an_address_only_for_https_the_http_port_is_closed_also_while_https_is_off()
    {
        var bound = IPAddress.Parse("192.168.1.10");
        foreach (var (state, port, address, closed) in new[]
        {
            (HttpsState.Off, 8080, "192.168.1.10", true), (HttpsState.Off, _https, "192.168.1.10", true), (HttpsState.Off, 8080, "10.250.80.10", false),
            (HttpsState.Testing, 8080, "192.168.1.10", true), (HttpsState.Testing, 8080, "::ffff:192.168.1.10", true), (HttpsState.Testing, _https, "192.168.1.10", false),
            (HttpsState.Testing, _redirect, "192.168.1.10", false), (HttpsState.Testing, 8080, "127.0.0.1", false),
        })
        {
            await Listeners.ApplyAsync(JsonSerializer.Serialize(Settings(state, bound.ToString()), JsonSerializerOptions.Web), Ct);
            Assert.Equal(closed, Listeners.IsClosed(new IPEndPoint(IPAddress.Parse(address), port)));
        }
    }

    [Fact]
    public async Task The_http_port_closes_and_opens_again_for_real()
    {
        var (first, second) = (HttpPorts.Single(uri => uri.Host == "127.0.0.1"), HttpPorts.Single(uri => uri.Host == "127.0.0.2"));
        using var client = new HttpClient();
        await Listeners.ApplyAsync(JsonSerializer.Serialize(Settings(HttpsState.Off, second.Host), JsonSerializerOptions.Web), Ct);
        await TurnedAwayAsync(() => client.GetStringAsync(new Uri(second, "/healthz"), Ct));
        Assert.Equal("Healthy", await client.GetStringAsync(new Uri(first, "/healthz"), Ct));
        await Listeners.ApplyAsync(null, Ct);
        await HttpWorksAsync();
    }

    [Theory]
    [InlineData(Portal)]
    [InlineData("192.168.1.10")]
    public async Task An_admin_signs_in_there_and_sees_who_homeport_takes_them_for(string host)
    {
        await StartAsync();
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        using var client = Client(out _);
        using var signingIn = Get(host, $"/test/signin?user={admin.Id}", peer: "192.168.1.50");
        using var signedIn = await client.SendAsync(signingIn, Ct);
        var cookies = signedIn.Headers.GetValues("Set-Cookie").Select(cookie => cookie.Split(';')[0]).ToList();
        Assert.Contains(cookies, cookie => cookie.StartsWith("__Host-", StringComparison.Ordinal));
        foreach (var (peer, words) in new[] { ("192.168.1.50", "your address as 192.168.1.50, at home"), ("192.168.1.1", "which hides your address") })
        {
            using var request = Get(host, "/admin/gate/https", peer: peer);
            request.Headers.Add("Cookie", string.Join("; ", cookies));
            using var response = await client.SendAsync(request, Ct);
            if (host != Portal && peer == "192.168.1.1")
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                continue;
            }

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
            Assert.Contains(words, page, StringComparison.Ordinal);
            Assert.Contains("HomePort's own HTTPS", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_api_only_reads_it()
    {
        await StartAsync();
        var admin = await _factory.AddUserAsync("https-api", GroupLevels.Admin);
        async Task<string> TokenAsync(params string[] scopes)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var (token, error) = await Confirmed.TokenAsync(scope.ServiceProvider, admin, "script", 30, scopes, Ct);
            Assert.Null(error);
            return token!.Token;
        }

        var (read, audit) = (await TokenAsync(AgentScopes.Read), await TokenAsync(AgentScopes.Read, AgentScopes.AuditRead));
        using var client = Client(out _);
        async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(HttpMethod method, string path, string token)
        {
            using var request = Get(Portal, "/api/admin/v1/" + path, peer: "203.0.113.7");
            request.Method = method;
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            return (response.StatusCode, text.StartsWith('{') ? JsonElement.Parse(text) : default);
        }

        var (_, https) = await CallAsync(HttpMethod.Get, "https", read);
        Assert.Equal(("testing", _https, true), (https.GetProperty("state").GetString(), https.GetProperty("port").GetInt32(), https.GetProperty("listening").GetBoolean()));
        Assert.Equal(("https", "203.0.113.7", false),
            (https.GetProperty("you").GetProperty("door").GetString()!.ToLowerInvariant(), https.GetProperty("you").GetProperty("address").GetString(), https.GetProperty("you").GetProperty("atHome").GetBoolean()));
        Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(HttpMethod.Get, "https/visitors", read)).Status);
        var (_, visitors) = await CallAsync(HttpMethod.Get, "https/visitors", audit);
        Assert.Contains(visitors.GetProperty("visitors").EnumerateArray(), seen => seen.GetProperty("visitor").GetProperty("address").GetString() == "203.0.113.7");
        Assert.NotEqual(HttpStatusCode.OK, (await CallAsync(HttpMethod.Put, "https", audit)).Status);
    }

    [Fact]
    public async Task Only_an_admin_on_the_page_who_confirms_changes_it_and_impossible_ports_and_addresses_are_refused()
    {
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        var good = new HttpsEdit(HttpsState.Testing, _https, _redirect, null, null, new HttpsSettings().Version());
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = true }, Ct));
        Assert.NotNull(await SaveAsync(admin, good));
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
        Assert.Equal("https.admin-only", (await SaveAsync(await _factory.AddUserAsync("https-coadmin", GroupLevels.CoAdmin), good))?.Code);
        foreach (var bad in new[]
        {
            good with { Port = 0 }, good with { Port = 65536 }, good with { RedirectPort = _https }, good with { Port = HttpPorts[0].Port },
            good with { Address = "192.168.1.99" }, good with { Address = "0.0.0.0" }, good with { Address = "example.com" }, good with { Address = "1" },
            good with { LocalAddress = "203.0.113.7" }, good with { LocalAddress = "127.0.0.1" }, good with { LocalAddress = "localhost" },
        })
        {
            Assert.Equal("validation", (await SaveAsync(admin, bad))?.Code);
        }

        // Where the proxy comes in, closing the http port would take HomePort off the air.
        Networks.Read = () => new NetworkFacts([(IPAddress.Parse("10.250.80.10"), IPNetwork.Parse("10.250.80.0/24"))], [], Container: true);
        Assert.Equal("validation", (await SaveAsync(admin, good with { Address = "10.250.80.10" }))?.Code);
        Assert.Equal(HttpsState.Off, (await SavedAsync()).State);

        Assert.Null(await SaveAsync(admin, good with { Address = "127.0.0.1", LocalAddress = "192.168.1.10" }));
        await UntilAsync(status => status.Https);
        Assert.Equal((HttpsState.Testing, "127.0.0.1"), ((await SavedAsync()).State, (await SavedAsync()).Address));
        Assert.Single(await _factory.AuditAsync(HttpsAdmin.UpdateAction));

        // A page from before that doesn't undo it.
        Assert.Equal("https.changed", (await SaveAsync(admin, good))?.Code);
        Assert.Equal("127.0.0.1", (await SavedAsync()).Address);
    }

    [Fact]
    public async Task Choosing_an_address_waits_to_be_confirmed_and_goes_back_by_itself()
    {
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
        var http = new IPEndPoint(IPAddress.Parse("192.168.1.10"), 8080);
        Assert.Null(await SaveAsync(admin, new HttpsEdit(HttpsState.Off, _https, _redirect, "192.168.1.10", null, new HttpsSettings().Version())));
        Assert.True(Listeners.IsClosed(http));
        Assert.Equal("address.pending", (await SaveAsync(admin, new HttpsEdit(HttpsState.Testing, _https, _redirect, null, null, (await SavedAsync()).Version())))?.Code);

        // Going back never asks, whatever saving asks for.
        await AskAsync(secondStep: true);
        var changes = _factory.Services.GetRequiredService<AddressChanges>();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var id = (await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), Ct)).Settings.Pending!.Id;
            Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(),
                () => AddressChanges.UndoAsync(AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(admin.Id, admin.Username, admin.GroupId, null)), id, Ct), Ct));
        }

        await changes.RefreshAsync(Ct);
        Assert.False(Listeners.IsClosed(http));
        Assert.Null((await SavedAsync()).Address);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_the_https_port_waits_too_and_only_counts_as_confirmed_over_a_new_connection(bool off)
    {
        var state = off ? HttpsState.Off : HttpsState.Testing;
        await StartAsync();
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, Expect100ContinueTimeout = Guard }) { Timeout = Guard };
        var cookies = new List<string>();
        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(HttpPorts[0], path)) { Content = content };
            request.Headers.Host = Portal;
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "10.250.80.1");
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-For", "203.0.113.7");
            request.Headers.Add("Origin", "https://" + Portal);
            request.Headers.ExpectContinue = content is LateContent;
            if (cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", cookies));
            }

            var response = await client.SendAsync(request, Ct);
            cookies.AddRange((response.Headers.TryGetValues("Set-Cookie", out var set) ? set : []).Select(cookie => cookie.Split(';')[0]));
            return response;
        }

        (await SendAsync(HttpMethod.Get, $"/test/signin?user={admin.Id}")).Dispose();
        string token;
        using (var page = await SendAsync(HttpMethod.Get, "/admin/tabs"))
        {
            token = System.Text.RegularExpressions.Regex.Match(await page.Content.ReadAsStringAsync(Ct), "name=\"__RequestVerificationToken\" value=\"([^\"]+)").Groups[1].Value;
        }

        // A confirmation on its way since before the change, so its connection can't be one of the idle ones that close.
        var late = new LateContent();
        var early = SendAsync(HttpMethod.Post, AddressEndpoints.ConfirmPath, late);
        await late.Reading.Task.WaitAsync(Guard, Ct);
        var before = await SavedAsync();
        Assert.Null(await SaveAsync(admin, new HttpsEdit(state, off ? _https : FreePort(), _redirect, before.Address, null, before.Version())));
        Assert.Equal(state, Listeners.Settings.State);

        string id;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            id = (await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), Ct)).Settings.Pending!.Id;
        }

        FormUrlEncodedContent Form() => new([new("__RequestVerificationToken", token), new(AddressEndpoints.IdField, id)]);

        // The browser is asked to send it again over another one.
        late.Text.SetResult(await Form().ReadAsByteArrayAsync(Ct));
        Uri again;
        using (var old = await early)
        {
            Assert.Equal((HttpStatusCode.TemporaryRedirect, true), (old.StatusCode, old.Headers.ConnectionClose));
            again = old.Headers.Location!;
        }

        using (var confirmed = await SendAsync(HttpMethod.Post, again.ToString(), Form()))
        {
            Assert.Equal("/admin/address?confirmed=yes", confirmed.Headers.Location!.ToString());
        }

        Assert.Equal(state, (await SavedAsync()).State);
    }

    [Fact]
    public async Task Connections_on_a_port_that_closes_are_ended()
    {
        async Task<TcpClient> OpenAsync(Uri address)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Parse(address.Host), address.Port, Ct);
            Assert.True(await AnswersAsync(tcp));
            return tcp;
        }

        async Task<bool> AnswersAsync(TcpClient tcp)
        {
            try
            {
                await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET /healthz HTTP/1.1\r\nHost: {Portal}\r\n\r\n"), Ct);
                // To the end of the chunked answer: its last bytes may come by themselves, and would pass for the next answer.
                var answer = new StringBuilder();
                var buffer = new byte[4096];
                while (!answer.ToString().EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await tcp.GetStream().ReadAsync(buffer, Ct).AsTask().WaitAsync(Guard, Ct);
                    if (read == 0)
                    {
                        return false;
                    }

                    answer.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        var (first, second) = (HttpPorts.Single(uri => uri.Host == "127.0.0.1"), HttpPorts.Single(uri => uri.Host == "127.0.0.2"));
        await using var backend = await GateBackend.StartAsync();
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = App, BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Host", App);
        socket.Options.SetRequestHeader("Origin", "https://" + App);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{first.Port}/ws"), Ct).WaitAsync(Guard, Ct);
        using var client = new HttpClient(new SocketsHttpHandler { Expect100ContinueTimeout = Guard }) { Timeout = Guard };
        using var upload = new LateContent();
        using var sending = new HttpRequestMessage(HttpMethod.Post, new Uri(first, "/upload")) { Content = upload };
        sending.Headers.Host = App;
        sending.Headers.ExpectContinue = true;
        sending.Headers.Add("Origin", "https://" + App);
        var uploading = client.SendAsync(sending, Ct);
        await upload.Reading.Task.WaitAsync(Guard, Ct);
        using var stays = await OpenAsync(first);
        using var goes = await OpenAsync(second);
        await Listeners.ApplyAsync(JsonSerializer.Serialize(Settings(HttpsState.Off, second.Host), JsonSerializerOptions.Web), Ct);
        Assert.False(await AnswersAsync(goes));

        // One in use elsewhere isn't cut off, also when the next change comes.
        await socket.SendAsync("still"u8.ToArray(), WebSocketMessageType.Text, true, Ct);
        var got = await socket.ReceiveAsync(new byte[100], Ct).WaitAsync(Guard, Ct);
        Assert.Equal((WebSocketMessageType.Text, 5), (got.MessageType, got.Count));
        upload.Text.SetResult(new byte[200_000]);
        using (var uploaded = await uploading)
        {
            Assert.Contains("200000", await uploaded.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // An idle one elsewhere closes too, for a browser to make a new one, which works.
        Assert.False(await AnswersAsync(stays));
        using var again = await OpenAsync(first);
    }

    [Fact]
    public async Task The_admin_command_turns_it_off_and_opens_the_http_port_again_whatever_waits()
    {
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
        await SetAsync(HttpsState.Testing);
        var before = await SavedAsync();
        Assert.Null(await SaveAsync(admin, new HttpsEdit(HttpsState.Testing, _https, _redirect, "192.168.1.10", null, before.Version())));

        for (var round = 0; round < 2; round++)
        {
            Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse(["reset-https"])!, _factory.Services, TextReader.Null, TextWriter.Null));
            await _factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
            var saved = await SavedAsync();
            Assert.Equal((HttpsState.Off, null, _https), (saved.State, saved.Address, saved.Port));
            Assert.False(Listeners.IsClosed(new IPEndPoint(IPAddress.Parse("192.168.1.10"), 8080)));
        }

        Assert.Equal("command line", Assert.Single(await _factory.AuditAsync(HttpsAdmin.ResetAction)).Username);
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.Null((await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), Ct)).Settings.Pending);
    }

    [Fact]
    public async Task Whoever_forwards_others_without_being_a_known_proxy_is_nobody_at_home_and_the_list_goes_with_https()
    {
        await StartAsync();
        using var client = Client(out _);
        var visitors = _factory.Services.GetRequiredService<SeenVisitors>();
        async Task<SeenVisitor> SeenAsync(string peer, bool forwards)
        {
            using var request = Get(Portal, "/signin", peer: peer);
            if (forwards)
            {
                request.Headers.Add("X-Forwarded-For", "203.0.113.9");
            }

            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return visitors.Latest().Select(seen => seen.Visitor).First(seen => seen.Peer == peer);
        }

        Assert.True((await SeenAsync("192.168.1.60", false)).AtHome);
        visitors.Clear();
        Assert.Equal(((string?)null, false, UnknownPeer.UnlistedProxy), await FactsAsync("192.168.1.60", true));

        // Also what it doesn't say so about.
        visitors.Clear();
        Assert.Equal(((string?)null, false, UnknownPeer.UnlistedProxy), await FactsAsync("192.168.1.60", false));
        Assert.True((await SeenAsync("192.168.1.50", false)).AtHome);
        // From the internet it's only an address like any other.
        Assert.Equal("203.0.113.7", (await SeenAsync("203.0.113.7", true)).Address);

        await SetAsync(HttpsState.Off);
        Assert.Empty(visitors.Latest());

        async Task<(string?, bool, UnknownPeer?)> FactsAsync(string peer, bool forwards) => await SeenAsync(peer, forwards) is var seen ? (seen.Address, seen.AtHome, seen.Why) : default;
    }

    [Fact]
    public async Task Apps_never_take_an_unknown_visitor_for_someone_at_home_nor_make_the_browser_insist_on_https()
    {
        await using var backend = await GateBackend.StartAsync();
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = App, BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await using var log = new StringWriter();
        _factory.Services.GetRequiredService<GateAccessLog>().Output = log;
        await StartAsync();
        using var client = Client(out _);
        foreach (var (peer, told) in new[] { ("203.0.113.7", "203.0.113.7"), ("192.168.1.50", "192.168.1.50"), ("192.168.1.1", EdgeRequests.NobodysAddress.ToString()) })
        {
            using var request = Get(App, "/?h=Strict-Transport-Security:max-age%3D31536000", peer: peer);
            using var response = await client.SendAsync(request, Ct);
            var headers = JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("headers");
            Assert.Equal((told, told), (headers.GetProperty("x-forwarded-for").GetString(), headers.GetProperty("x-real-ip").GetString()));
            Assert.False(response.Headers.Contains("Strict-Transport-Security"));
        }

        Assert.False(SetupOptions.IsLocal(EdgeRequests.NobodysAddress));

        // The gate's log says who connected instead, as somebody else than the visitor.
        for (var until = Environment.TickCount64 + (long)Guard.TotalMilliseconds; log.ToString().Count(c => c == '\n') < 3 && Environment.TickCount64 < until;)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Equal(
            [("203.0.113.7", null, null), ("192.168.1.50", null, null), (null, "192.168.1.1", "Gateway")],
            log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonElement.Parse(line)).Select(line => (
                line.GetProperty("client").GetString(), line.TryGetProperty("passedOnBy", out var by) ? by.GetString() : null, line.TryGetProperty("clientUnknown", out var why) ? why.GetString() : null)));
    }

    [Fact]
    public async Task Certificates_that_cant_be_read_are_the_reason_shown_and_logged_once()
    {
        _noCertificates.On = true;
        await SetAsync(HttpsState.Testing);
        await UntilAsync(status => status.Problem is not null);
        await AgainAsync();
        Assert.Equal((false, false), (Listeners.Status.Https, Listeners.Status.Redirect));
        Assert.Contains("couldn't read its certificates", Listeners.Status.Problem, StringComparison.Ordinal);
        Assert.Equal(1, Logged());

        _noCertificates.On = false;
        await UntilAsync(status => status is { Https: true, Redirect: true, Problem: null });

        // Open ones stay open.
        _noCertificates.On = true;
        Listeners.CertificatesChanged();
        await UntilAsync(status => status.Problem is not null);
        await AgainAsync();
        Assert.Equal((true, true), (Listeners.Status.Https, Listeners.Status.Redirect));
        Assert.Contains("couldn't read its certificates", Listeners.Status.Problem, StringComparison.Ordinal);
        Assert.Equal(2, Logged());

        // Past the first wait of 2 seconds.
        Task AgainAsync() => Task.Delay(TimeSpan.FromSeconds(3), Ct);

        int Logged() => _factory.Logs.Entries.Count(entry => entry.Category == typeof(EdgeListeners).FullName && entry.Message.Contains("failed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(4, 16)]
    [InlineData(5, 30)]
    [InlineData(1000, 30)]
    public void Certificates_that_cant_be_read_are_tried_less_and_less_often(int failed, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), EdgeListeners.ReadAgainAfter(failed));

    [Fact]
    public async Task Settings_that_cant_be_read_at_the_start_dont_keep_homeport_from_starting()
    {
        _noSettings.On = true;
        await Listeners.LoadAsync(Ct);
        Assert.Equal(HttpsState.Off, Listeners.Settings.State);
    }

    [Fact]
    public async Task A_removed_certificate_stops_soon_a_damaged_one_comes_back_and_the_made_up_one_stays_the_same()
    {
        var wildcard = await AddCertificateAsync("wildcard", "*.example.com");
        var portal = await AddCertificateAsync("portal", Portal);
        var folder = _factory.Services.GetRequiredService<CertificateFiles>().Folder;
        var aside = Directory.CreateDirectory(Path.Combine(_factory.DataPath, "aside")).FullName;
        foreach (var file in Directory.GetFiles(folder))
        {
            File.Move(file, Path.Combine(aside, Path.GetFileName(file)));
        }

        await StartAsync();
        var madeUp = await ShownAsync(Portal);
        Assert.DoesNotContain(madeUp, new[] { wildcard, portal });
        Listeners.CertificatesChanged();
        await Task.Delay(200, Ct);
        Assert.Equal(madeUp, await ShownAsync(Portal));

        // Nobody says so, but it's tried again well before the usual look.
        foreach (var file in Directory.GetFiles(aside))
        {
            File.Move(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        await ShowsAsync(portal);
        await _factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            var settings = await store.GetAsync<CertificateSettings>(CertificateSettings.Section, Ct);
            settings.Items.RemoveAll(item => item.Id == "portal");
            await store.SaveAsync(CertificateSettings.Section, settings, Ct);
        });
        Listeners.CertificatesChanged();
        await ShowsAsync(wildcard);

        async Task ShowsAsync(string certificate)
        {
            var until = Environment.TickCount64 + 15_000;
            while (await ShownAsync(Portal) != certificate)
            {
                Assert.True(Environment.TickCount64 < until, "Another certificate is still used.");
                await Task.Delay(50, Ct);
            }
        }
    }

    [Fact]
    public async Task The_http_port_closes_on_the_cards_other_addresses_too()
    {
        var lan = IPAddress.Parse("192.168.1.10");
        var (v6, other) = (IPAddress.Parse("2001:db8::10"), IPAddress.Parse("10.250.80.10"));
        Networks.Read = () => new NetworkFacts(
            [(lan, IPNetwork.Parse("192.168.1.0/24")), (v6, IPNetwork.Parse("2001:db8::/64")), (other, IPNetwork.Parse("10.250.80.0/24"))], [], Container: true, [[lan, v6], [other]]);
        Networks.Refresh();
        await Listeners.ApplyAsync(JsonSerializer.Serialize(Settings(HttpsState.Testing, lan.ToString()), JsonSerializerOptions.Web), Ct);
        Assert.Equal((true, true, false, false),
            (Listeners.IsClosed(new IPEndPoint(lan, 8080)), Listeners.IsClosed(new IPEndPoint(v6, 8080)), Listeners.IsClosed(new IPEndPoint(other, 8080)), Listeners.IsClosed(new IPEndPoint(lan, _https))));
    }

    /// <summary>A form that's only written once the test has it, after HomePort started to read it.</summary>
    private sealed class LateContent : HttpContent
    {
        public LateContent() => Headers.ContentType = new("application/x-www-form-urlencoded");

        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<byte[]> Text { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Reading.SetResult();
            await stream.WriteAsync(await Text.Task, Ct);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class Stopped : TimeProvider
    {
        public long Now { get; set; }

        public override long GetTimestamp() => Now;
    }

    private static HttpRequestMessage Get(string name, string path, string? host = null, string? peer = null, Version? version = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{name}{path}")
        {
            Version = version ?? HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Host = host;
        if (peer is not null)
        {
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, peer);
        }

        return request;
    }

    // Every name leads to the https port; the certificate is only looked at.
    private HttpMessageInvoker Invoker(Action<X509Certificate>? shown) => new(Handler(shown));

    private SocketsHttpHandler Handler(Action<X509Certificate>? shown) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        SslOptions =
        {
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                // Any certificate is fine: the tests compare which one it was.
                shown?.Invoke(certificate!);
                return certificate is not null;
            },
        },
        ConnectCallback = async (_, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, _https, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        },
    };

    /// <param name="shown">The fingerprint of the certificate HomePort showed last.</param>
    private HttpClient Client(out Func<string?> shown)
    {
        string? last = null;
        shown = () => last;
        return new HttpClient(Handler(certificate => last = Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData())))) { Timeout = Guard };
    }

    // HttpClient always sets a connection up with the name in Host, so by hand.
    private async Task<HttpStatusCode> StatusOnPortalsConnectionAsync(string host)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _https, Ct);
        await using var tls = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) => certificate is not null);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Portal }, Ct);
        await tls.WriteAsync(Encoding.ASCII.GetBytes($"GET /signin HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"), Ct);
        using var reader = new StreamReader(tls, Encoding.ASCII);
        var line = await reader.ReadLineAsync(Ct);
        return (HttpStatusCode)int.Parse(line!.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<string?> ShownAsync(string name)
    {
        using var client = Client(out var shown);
        using var response = await client.SendAsync(Get(name, "/healthz"), Ct);
        return shown();
    }

    private HttpsSettings Settings(HttpsState state, string address = "127.0.0.1") => new() { State = state, Port = _https, RedirectPort = _redirect, Address = address, LocalAddress = "192.168.1.10" };

    private async Task StartAsync()
    {
        await SetAsync(HttpsState.Testing);
        await UntilAsync(status => status is { Https: true, Redirect: true });
    }

    private async Task SetAsync(HttpsState state)
    {
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(HttpsSettings.Section, Settings(state), Ct));
        await Listeners.LoadAsync(Ct);
        Listeners.CertificatesChanged();
    }

    private async Task UntilAsync(Func<EdgeStatus, bool> reached)
    {
        var until = Environment.TickCount64 + (long)Guard.TotalMilliseconds;
        while (!reached(Listeners.Status))
        {
            Assert.True(Environment.TickCount64 < until, $"Still {Listeners.Status}. {string.Join('\n', _factory.Logs.Entries.TakeLast(5))}");
            await Task.Delay(20, Ct);
        }
    }

    private async Task HttpWorksAsync()
    {
        using var client = new HttpClient();
        foreach (var address in HttpPorts)
        {
            Assert.Equal("Healthy", await client.GetStringAsync(new Uri(address, "/healthz"), Ct));
        }
    }

    // HttpClient has another exception for a connection that's closed before it looked at it.
    private static async Task TurnedAwayAsync(Func<Task> request)
    {
        var exception = await Record.ExceptionAsync(request);
        Assert.True(exception is HttpRequestException or SocketException, exception?.ToString() ?? "It was answered.");
    }

    private static async Task<bool> OpensAsync(int port)
    {
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // Below the numbers the system gives out itself, to HomePort's own http port 0 as well as to any outgoing connection, so
    // nothing takes it in the meantime. Never the same one twice in a run.
    private static int FreePort()
    {
        while (true)
        {
            var port = Random.Shared.Next(20_000, 30_000);
            if (!GivenOut.TryAdd(port, true))
            {
                continue;
            }

            try
            {
                using var listener = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
                listener.Start();
                return port;
            }
            catch (SocketException)
            {
                // Something else has it, or Windows keeps it for itself.
            }
        }
    }

    private async Task<HttpsSettings> SavedAsync() =>
        HttpsSettings.Parse(await _factory.QueryAsync(db => db.Settings.Where(s => s.Name == HttpsSettings.Section).Select(s => s.Json).SingleOrDefaultAsync(Ct)))!;

    private Task AskAsync(bool secondStep) =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = secondStep }, Ct));

    private async Task<AdminError?> SaveAsync(User user, HttpsEdit edit, bool confirmed = true)
    {
        AdminError? error;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var call = AdminCall.ForPage(scope.ServiceProvider, confirmed ? Confirmed.Caller(scope.ServiceProvider, user) : new CurrentUser(user.Id, user.Username, user.GroupId, "not-confirmed"));
            error = await AdminWrite.RunAsync(call.Db, () => HttpsAdmin.SaveAsync(call, edit, Portal, null, Ct), Ct);
        }

        await _factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
        return error;
    }

    private async Task<string> AddCertificateAsync(string id, params string[] names)
    {
        using var leaf = _made.Leaf(names);
        var (certificate, problem) = CertificateReader.Read(
            MadeCertificates.Bytes(leaf.ExportCertificatePem(), _made.Intermediate.ExportCertificatePem(), MadeCertificates.KeyPem(leaf)), null, null, DateTime.UtcNow);
        using (certificate)
        {
            Assert.Null(problem);
            await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
            var user = await _factory.QueryAsync(db => db.Users.FirstOrDefaultAsync(u => u.Username == "certificates", Ct)) ?? await _factory.AddUserAsync("certificates", GroupLevels.Admin);
            await using var scope = _factory.Services.CreateAsyncScope();
            var seen = (await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<CertificateSettings>(CertificateSettings.Section, Ct)).Find(id)?.Version();
            var call = AdminCall.ForPage(scope.ServiceProvider, Confirmed.Caller(scope.ServiceProvider, user));
            Assert.Null(await AdminWrite.RunAsync(call.Db, () => CertificatesAdmin.SaveAsync(call, id, certificate!, seen, null, Ct), Ct));
        }

        await _factory.Services.GetRequiredService<CertificateHousekeeping>().RunAsync(Ct);
        return Convert.ToHexStringLower(SHA256.HashData(leaf.RawData));
    }
}
