using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>
/// HomePort on real loopback ports, one HTTP/1.1 (as it listens today) and one HTTP/2, in front of a
/// <see cref="StreamingBackend"/>. The access log and the HomePort bar are on: both sit in the way of an answer's body.
/// </summary>
public sealed class StreamingFixture : IAsyncLifetime
{
    public StreamingBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    /// <summary>HomePort's HTTP/1.1 and HTTP/2 addresses.</summary>
    public Uri Http1 { get; private set; } = null!;

    public Uri Http2 { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Backend = await StreamingBackend.StartAsync();
        Factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://portal.example.com"), (SharedCookie.Setting, SharedCookie.Domain), ("HomePort:GateAccessLog", "true")],
        };
        Factory.UseKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
        });
        Factory.StartServer();
        Factory.Services.GetRequiredService<GateAccessLog>().Output = TextWriter.Null;
        var addresses = Factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToList();
        (Http1, Http2) = (new Uri(addresses[0]), new Uri(addresses[1]));
        await Factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
            GatedApp App(string host, string backend) => new() { Host = host, BackendUrl = backend, AllowLocalBackend = true, MinGroupId = GroupLevels.User, InjectBar = true };
            var quick = App("quick.example.com", Backend.Url);
            quick.ActivityTimeoutSeconds = GateRules.MinActivityTimeoutSeconds;
            var secure = App("secure.example.com", Backend.SecureUrl);
            secure.AcceptAnyCertificate = true;
            var path = App("portal.example.com", Backend.Url);
            (path.PathPrefix, path.StripPathPrefix, path.SameOriginConfirmed) = ("/live", true, true);
            var nameless = App("nameless.example.com", Backend.Url);
            nameless.HeaderRules = [new() { Direction = GateHeaderDirection.Response, Action = GateHeaderAction.Remove, Name = "Server" }];
            db.GatedApps.AddRange(App("app.example.com", Backend.Url), quick, secure, path, nameless);
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

/// <summary>What must pass through the gate as it happens (docs/gate.md "What works through the gate"), over real connections.</summary>
public sealed class GateStreamingTests(StreamingFixture fixture) : IClassFixture<StreamingFixture>
{
    // Only turns a hang into a failure.
    private static readonly TimeSpan Guard = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("nameless.example.com", false)]
    [InlineData("nameless.example.com", true)]
    [InlineData("portal.example.com", false)]
    public async Task No_answer_names_the_server_homeport_runs_on(string host, bool http2)
    {
        using var client = Client(http2);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(http2 ? fixture.Http2 : fixture.Http1, "/"));
        request.Headers.Host = host;
        request.Headers.Add("Cookie", (await SignInAsync()).Cookie);
        if (http2)
        {
            (request.Version, request.VersionPolicy) = (HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact);
        }

        using var response = await client.SendAsync(request, Cancel);

        Assert.False(response.Headers.Contains("Server"));
    }

    [Theory]
    [InlineData("app.example.com", "/ws", false)]
    [InlineData("secure.example.com", "/ws", false)]
    [InlineData("portal.example.com", "/live/ws", false)]
    [InlineData("app.example.com", "/ws", true)]
    public async Task A_websocket_carries_text_and_large_binary_messages_and_its_subprotocol(string host, string path, bool http2)
    {
        var id = NewId();
        using var client = Client(http2);
        using var socket = await ConnectAsync(host, $"{path}?id={id}", (await SignInAsync()).Cookie, http2 ? client : null, protocols: ["chat.v1", "chat.v2"]);
        var large = new byte[5 * 1024 * 1024];
        new Random(1).NextBytes(large);

        await socket.SendAsync(Encoding.UTF8.GetBytes("grüße"), WebSocketMessageType.Text, true, Cancel);
        var (textType, text) = await ReceiveAsync(socket);
        // Sending and receiving at once: the app echoes each part while the rest is still on its way.
        var sending = socket.SendAsync(large, WebSocketMessageType.Binary, true, Cancel);
        var (binaryType, binary) = await ReceiveAsync(socket);
        await sending;

        Assert.Equal("chat.v2", socket.SubProtocol);
        Assert.Equal((WebSocketMessageType.Text, "grüße"), (textType, Encoding.UTF8.GetString(text)));
        Assert.Equal(WebSocketMessageType.Binary, binaryType);
        Assert.True(large.AsSpan().SequenceEqual(binary));
    }

    [Fact]
    public async Task A_websocket_closes_cleanly_from_either_side_with_its_code_and_reason()
    {
        var cookie = (await SignInAsync()).Cookie;
        var id = NewId();
        using var byBrowser = await ConnectAsync("app.example.com", $"/ws?id={id}", cookie);
        using var byApp = await ConnectAsync("app.example.com", $"/ws?id={NewId()}", cookie);

        await byBrowser.CloseAsync((WebSocketCloseStatus)4002, "tab closed", Cancel).WaitAsync(Guard, Cancel);
        await byApp.SendAsync("close"u8.ToArray(), WebSocketMessageType.Text, true, Cancel);
        var closing = await byApp.ReceiveAsync(new byte[100], Cancel).AsTask(Guard);
        await byApp.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Cancel);

        Assert.Equal(((WebSocketCloseStatus?)4002, "tab closed"), await fixture.Backend.Call(id).Closed.Task.WaitAsync(Guard, Cancel));
        Assert.Equal(WebSocketState.Closed, byBrowser.State);
        Assert.Equal(WebSocketMessageType.Close, closing.MessageType);
        Assert.Equal(((WebSocketCloseStatus?)4001, "app is done"), (byApp.CloseStatus, byApp.CloseStatusDescription));
    }

    [Fact]
    public async Task A_quiet_websocket_ends_at_its_apps_idle_timeout_and_not_before()
    {
        var cookie = (await SignInAsync()).Cookie;
        var id = NewId();
        using var patient = await ConnectAsync("app.example.com", $"/ws?id={NewId()}", cookie);
        var opening = System.Diagnostics.Stopwatch.StartNew();
        using var quick = await ConnectAsync("quick.example.com", $"/ws?id={id}", cookie);

        // Nothing is sent either way; the app with the shortest timeout is cut off, on both sides.
        await Assert.ThrowsAsync<WebSocketException>(() => quick.ReceiveAsync(new byte[100], Cancel).AsTask(Guard));
        var lasted = opening.Elapsed;
        await fixture.Backend.Call(id).Gone.Task.WaitAsync(Guard, Cancel);
        await patient.SendAsync("still here"u8.ToArray(), WebSocketMessageType.Text, true, Cancel);

        // Half a second for timers that round down; slowness only makes it longer.
        Assert.True(lasted > TimeSpan.FromSeconds(GateRules.MinActivityTimeoutSeconds - 0.5), $"Ended after {lasted}.");
        Assert.Equal("still here", Encoding.UTF8.GetString((await ReceiveAsync(patient)).Body));
    }

    [Theory]
    [InlineData("app.example.com", "/events", false)]
    [InlineData("portal.example.com", "/live/events", false)]
    [InlineData("secure.example.com", "/events", true)]
    public async Task Server_sent_events_arrive_one_by_one_and_the_app_hears_when_the_browser_leaves(string host, string path, bool http2)
    {
        var call = fixture.Backend.Call(NewId(out var id));
        using var client = Client(http2);
        using var request = Request(HttpMethod.Get, host, $"{path}?id={id}", (await SignInAsync()).Cookie, http2);
        request.Headers.Accept.ParseAdd("text/event-stream");
        await call.ToSend.Writer.WriteAsync("one", Cancel);
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel).WaitAsync(Guard, Cancel))
        {
            using var events = new StreamReader(await response.Content.ReadAsStreamAsync(Cancel));
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            foreach (var next in new[] { "one", "two", "three" })
            {
                // Each is only sent once the one before it was read here.
                if (next != "one")
                {
                    await call.ToSend.Writer.WriteAsync(next, Cancel);
                }

                Assert.Equal("data: " + next, await events.ReadLineAsync(Cancel).AsTask().WaitAsync(Guard, Cancel));
                Assert.Equal(string.Empty, await events.ReadLineAsync(Cancel).AsTask().WaitAsync(Guard, Cancel));
            }
        }

        await call.Gone.Task.WaitAsync(Guard, Cancel);
    }

    [Fact]
    public async Task A_long_poll_waits_for_the_apps_answer()
    {
        var call = fixture.Backend.Call(NewId(out var id));
        using var client = Client(http2: false);
        using var request = Request(HttpMethod.Get, "app.example.com", $"/poll?id={id}", (await SignInAsync()).Cookie);

        var answer = client.SendAsync(request, Cancel);
        await call.Arrived.Task.WaitAsync(Guard, Cancel);
        Assert.False(answer.IsCompleted);
        await call.ToSend.Writer.WriteAsync("news", Cancel);
        using var response = await answer.WaitAsync(Guard, Cancel);

        Assert.Equal("news", await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task A_grpc_call_streams_both_ways_and_ends_with_its_trailers_over_http2()
    {
        var call = fixture.Backend.Call(NewId(out var id));
        using var client = Client(http2: true);
        using var body = new DuplexContent();
        using var request = Request(HttpMethod.Post, "secure.example.com", $"/grpc?id={id}", (await SignInAsync()).Cookie, http2: true);
        request.Headers.TE.ParseAdd("trailers");
        request.Content = body;
        body.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

        var answer = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        await body.SendAsync("ping");
        using var response = await answer.WaitAsync(Guard, Cancel);
        await using var stream = await response.Content.ReadAsStreamAsync(Cancel);
        var first = new byte[4];
        await stream.ReadExactlyAsync(first, Cancel).AsTask().WaitAsync(Guard, Cancel);
        // The answer has begun and the request isn't over.
        await body.SendAsync("pong");
        body.Finish();
        using var rest = new StreamReader(stream);

        Assert.Equal("ping", Encoding.ASCII.GetString(first));
        Assert.Equal("pong", await rest.ReadToEndAsync(Cancel).WaitAsync(Guard, Cancel));
        Assert.Equal("0", Assert.Single(response.TrailingHeaders.GetValues("grpc-status")));
        Assert.Equal("HTTP/2", call.Protocol);
        Assert.Equal("trailers", call.Headers["TE"]);
    }

    [Fact]
    public async Task Ranges_reach_the_app_so_players_can_seek_and_downloads_resume()
    {
        var cookie = (await SignInAsync()).Cookie;
        using var client = Client(http2: false);
        using var request = Request(HttpMethod.Get, "app.example.com", $"/file?id={NewId()}", cookie);
        request.Headers.Range = new RangeHeaderValue(5, 9);
        request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"f1\""));
        using var part = await client.SendAsync(request, Cancel);
        using var beyond = Request(HttpMethod.Get, "app.example.com", $"/file?id={NewId()}", cookie);
        beyond.Headers.Range = new RangeHeaderValue(100, 200);
        using var refused = await client.SendAsync(beyond, Cancel);

        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("bytes 5-9/20", part.Content.Headers.ContentRange?.ToString());
        Assert.Equal(StreamingBackend.File[5..10], await part.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, refused.StatusCode);
    }

    [Fact]
    public async Task A_large_download_is_never_held_in_memory()
    {
        const long size = 256L * 1024 * 1024;
        var call = fixture.Backend.Call(NewId(out var id));
        using var client = Client(http2: false);
        using var request = Request(HttpMethod.Get, "app.example.com", $"/download?id={id}&bytes={size}", (await SignInAsync()).Cookie);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        await using var stream = await response.Content.ReadAsStreamAsync(Cancel);
        var buffer = new byte[1024 * 1024];
        long received = 0, ahead = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, Cancel)) > 0)
        {
            received += read;
            ahead = Math.Max(ahead, call.Bytes - received);
        }

        Assert.Equal(size, received);
        // The app may only get ahead by what the operating system's socket buffers hold, never by the whole file.
        Assert.True(ahead < size / 2, $"The app was {ahead / 1024 / 1024} MB ahead of the browser.");
    }

    [Fact]
    public async Task A_browser_that_leaves_ends_the_apps_work()
    {
        var cookie = (await SignInAsync()).Cookie;
        var download = fixture.Backend.Call(NewId(out var downloadId));
        var upload = fixture.Backend.Call(NewId(out var uploadId));
        var socket = fixture.Backend.Call(NewId(out var socketId));
        using var client = Client(http2: false);

        using (var request = Request(HttpMethod.Get, "app.example.com", $"/download?id={downloadId}&bytes={long.MaxValue / 2}", cookie))
        using (await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel))
        {
        }

        using (var leaving = CancellationTokenSource.CreateLinkedTokenSource(Cancel))
        using (var body = new DuplexContent())
        using (var request = Request(HttpMethod.Post, "app.example.com", $"/upload?id={uploadId}", cookie))
        {
            request.Content = body;
            var sending = client.SendAsync(request, leaving.Token);
            await body.SendAsync(new string('x', 64 * 1024));
            await upload.FirstBytes.Task.WaitAsync(Guard, Cancel);
            await leaving.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        }

        using (var open = await ConnectAsync("app.example.com", $"/ws?id={socketId}", cookie))
        {
            open.Abort();
        }

        await download.Gone.Task.WaitAsync(Guard, Cancel);
        await upload.Gone.Task.WaitAsync(Guard, Cancel);
        await socket.Gone.Task.WaitAsync(Guard, Cancel);
    }

    [Fact]
    public async Task An_app_that_dies_halfway_never_looks_like_a_complete_answer()
    {
        var call = fixture.Backend.Call(NewId(out var id));
        using var client = Client(http2: false);
        using var request = Request(HttpMethod.Get, "app.example.com", $"/broken?id={id}", (await SignInAsync()).Cookie);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        await using var stream = await response.Content.ReadAsStreamAsync(Cancel);
        var half = new byte[4];
        await stream.ReadExactlyAsync(half, Cancel);
        await call.ToSend.Writer.WriteAsync("die", Cancel);

        Assert.Equal("half", Encoding.ASCII.GetString(half));
        await Assert.ThrowsAnyAsync<IOException>(() => stream.ReadAsync(new byte[10], Cancel).AsTask().WaitAsync(Guard, Cancel));
    }

    [Theory]
    [InlineData("app.example.com", "")]
    [InlineData("portal.example.com", "/live")]
    public async Task Without_access_no_stream_ever_reaches_the_app(string host, string prefix)
    {
        var guest = NewId();
        var below = (await SignInAsync(GroupLevels.Guest)).Cookie;
        using var client = Client(http2: false);
        foreach (var path in new[] { "/events", "/poll", "/download", "/grpc" })
        {
            using var request = Request(HttpMethod.Get, host, $"{prefix}{path}?id={guest}", cookie: null);
            using var refused = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        var noOne = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(host, $"{prefix}/ws?id={guest}", cookie: null));
        var notAllowed = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(host, $"{prefix}/ws?id={guest}", below));
        using var http2 = Client(http2: true);
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(host, $"{prefix}/ws?id={guest}", cookie: null, http2));

        Assert.Contains("401", noOne.Message, StringComparison.Ordinal);
        Assert.Contains("403", notAllowed.Message, StringComparison.Ordinal);
        Assert.False(fixture.Backend.Call(guest).Arrived.Task.IsCompleted);
    }

    [Fact]
    public async Task A_connection_opened_while_signed_in_stays_open_after_sign_out_but_no_new_one_opens()
    {
        var (user, cookie) = await SignInAsync();
        var call = fixture.Backend.Call(NewId(out var id));
        using var client = Client(http2: false);
        using var socket = await ConnectAsync("app.example.com", $"/ws?id={NewId()}", cookie);
        using var request = Request(HttpMethod.Get, "app.example.com", $"/events?id={id}", cookie);
        await call.ToSend.Writer.WriteAsync("before", Cancel);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        using var events = new StreamReader(await response.Content.ReadAsStreamAsync(Cancel));

        await fixture.Factory.UpdateAsync(db => UserRules.RevokeSessionsAsync(db, user.Id, DateTime.UtcNow, Cancel));
        // A change to the gate's settings doesn't cut open connections either.
        await fixture.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        await socket.SendAsync("after"u8.ToArray(), WebSocketMessageType.Text, true, Cancel);
        await call.ToSend.Writer.WriteAsync("after", Cancel);
        call.ToSend.Writer.Complete();

        Assert.Equal("after", Encoding.UTF8.GetString((await ReceiveAsync(socket)).Body));
        Assert.Equal("data: before\n\ndata: after\n\n", await events.ReadToEndAsync(Cancel).WaitAsync(Guard, Cancel));
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync("app.example.com", $"/ws?id={NewId()}", cookie));
        Assert.Contains("401", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://app.example.com", true)]
    [InlineData("https://portal.example.com:8443", true)]
    [InlineData(null, true)]
    [InlineData("https://evil.example", false)]
    [InlineData("https://notexample.com", false)]
    [InlineData("null", false)]
    public async Task Another_sites_page_cant_open_a_websocket_with_the_organizr_cookie(string? origin, bool opens)
    {
        var username = "compat-" + NewId();
        await fixture.Factory.UpdateAsync(async db =>
        {
            var user = new User { Username = username, GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            user.PasswordHash = LocalPasswords.Hash(user, "Correct-horse-1");
            db.Users.Add(user);
            await db.SaveChangesAsync(Cancel);
        });
        using var portal = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = fixture.Http1 };
        using var login = await SigninFixture.CompatLoginAsync(portal, SigninFixture.NewIp(), ("username", username), ("password", "Correct-horse-1"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No Organizr cookie");

        // As Chromium sends it: Origin, but no Sec-Fetch-Site.
        var connecting = ConnectAsync("app.example.com", $"/ws?id={NewId()}", $"{name}={token}", origin: origin);

        if (opens)
        {
            using var socket = await connecting;
            Assert.Equal(WebSocketState.Open, socket.State);
        }
        else
        {
            Assert.Contains("401", (await Assert.ThrowsAsync<WebSocketException>(() => connecting)).Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("cross-site", "https://app.example.com", ".example.com", true)]
    [InlineData("same-origin", "https://evil.example", ".example.com", false)]
    [InlineData(null, "https://other.example.com", ".example.com", false)]
    [InlineData(null, "https://other.example.com", null, true)]
    [InlineData(null, "https://app.example.com", null, false)]
    [InlineData(null, "https://neighbour.example.net", ".home.example.net", true)]
    [InlineData(null, "null", ".example.com", true)]
    [InlineData(null, null, null, false)]
    public void Without_sec_fetch_site_the_origin_says_which_site_asked(string? fetchSite, string? origin, string? cookieDomain, bool crossSite)
    {
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
        request.Headers["Sec-Fetch-Site"] = fetchSite;
        request.Headers.Origin = origin;

        Assert.Equal(crossSite, GateRules.IsCrossSite(request, "app.example.com", cookieDomain));
    }

    [Theory]
    [InlineData("https", "https://app.example.com", false)]
    [InlineData("https", "http://app.example.com", true)]
    [InlineData("https", "http://other.example.com", true)]
    [InlineData("http", "http://app.example.com", false)]
    [InlineData("http", "https://other.example.com", false)]
    public void The_origins_scheme_has_to_fit(string scheme, string origin, bool crossSite)
    {
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
        request.Scheme = scheme;
        request.Headers.Origin = origin;

        Assert.Equal(crossSite, GateRules.IsCrossSite(request, "app.example.com", ".example.com"));
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];

    private static string NewId(out string id) => id = NewId();

    private async Task<(User User, string Cookie)> SignInAsync(int group = GroupLevels.User)
    {
        var user = await fixture.Factory.AddUserAsync("stream-" + NewId(), group);
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = fixture.Http1 };
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var session = SigninFixture.SetCookies(response).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal));
        return (user, SigninFixture.OverHttps(session));
    }

    private HttpClient Client(bool http2) =>
        new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = http2 ? fixture.Http2 : fixture.Http1, Timeout = Timeout.InfiniteTimeSpan };

    private static HttpRequestMessage Request(HttpMethod method, string host, string path, string? cookie, bool http2 = false)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative))
        {
            Version = http2 ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Host = host;
        // As the reverse proxy in front says it; HomePort's own cookie only counts over https.
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return request;
    }

    /// <summary>Opens a WebSocket, over HTTP/2 when given that <paramref name="http2"/> client.</summary>
    private async Task<ClientWebSocket> ConnectAsync(string host, string path, string? cookie, HttpClient? http2 = null, string[]? protocols = null, string? origin = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Host", host);
        socket.Options.SetRequestHeader("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            socket.Options.SetRequestHeader("Cookie", cookie);
        }

        if (origin is not null)
        {
            socket.Options.SetRequestHeader("Origin", origin);
        }

        foreach (var protocol in protocols ?? [])
        {
            socket.Options.AddSubProtocol(protocol);
        }

        if (http2 is not null)
        {
            socket.Options.HttpVersion = HttpVersion.Version20;
            socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }

        try
        {
            var target = new Uri(http2 is null ? fixture.Http1 : fixture.Http2, path);
            await socket.ConnectAsync(new UriBuilder(target) { Scheme = "ws" }.Uri, http2, Cancel).WaitAsync(Guard, Cancel);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<(WebSocketMessageType Type, byte[] Body)> ReceiveAsync(ClientWebSocket socket)
    {
        using var body = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, Cancel).AsTask(Guard);
            body.Write(buffer, 0, received.Count);
            if (received.EndOfMessage)
            {
                return (received.MessageType, body.ToArray());
            }
        }
    }

    /// <summary>A request body sent piece by piece as the test goes, each one at once.</summary>
    private sealed class DuplexContent : HttpContent
    {
        private readonly System.Threading.Channels.Channel<byte[]> _pieces = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();

        public async Task SendAsync(string text) => await _pieces.Writer.WriteAsync(Encoding.ASCII.GetBytes(text), Cancel);

        public void Finish() => _pieces.Writer.Complete();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, Cancel);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await foreach (var piece in _pieces.Reader.ReadAllAsync(cancellationToken))
            {
                await stream.WriteAsync(piece, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

internal static class GuardedTasks
{
    /// <summary>The task, failing instead of hanging after <paramref name="guard"/>.</summary>
    public static Task<T> AsTask<T>(this Task<T> task, TimeSpan guard) => task.WaitAsync(guard, TestContext.Current.CancellationToken);
}
