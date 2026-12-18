using System.Net;
using HomePort.Web.Users.Avatars;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Avatars;

public sealed class AvatarHttpTests
{
    private static readonly byte[] Png = TestImages.Png;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("127.0.0.1", true, false)]
    [InlineData("::1", true, false)]
    [InlineData("::ffff:127.0.0.1", true, false)]
    [InlineData("169.254.169.254", true, false)]
    [InlineData("fe80::1", true, false)]
    [InlineData("0.0.0.0", true, false)]
    [InlineData("224.0.0.1", true, false)]
    [InlineData("10.1.2.3", false, false)]
    [InlineData("192.168.1.10", false, false)]
    [InlineData("172.20.0.5", false, false)]
    [InlineData("fd00::5", false, false)]
    [InlineData("10.1.2.3", true, true)]
    [InlineData("192.168.1.10", true, true)]
    [InlineData("93.184.216.34", false, true)]
    [InlineData("2606:4700::1111", false, true)]
    public void Loopback_and_link_local_are_always_refused_and_private_only_for_the_provider(string address, bool allowPrivate, bool allowed) =>
        Assert.Equal(allowed, AvatarHttp.IsAllowedAddress(IPAddress.Parse(address), allowPrivate));

    [Theory]
    [InlineData("http://idp.example.test/me.png")]
    [InlineData("https://user:pass@idp.example.test/me.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative.png")]
    [InlineData("")]
    public async Task Only_plain_https_urls_are_fetched(string url)
    {
        using var stub = new StubHttpHandler { Respond = _ => Image(Png) };
        var http = NewClient(stub);

        Assert.Null(await http.DownloadPictureAsync(url, null, Cancel));
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task A_picture_is_downloaded_and_its_type_checked()
    {
        using var stub = new StubHttpHandler { Respond = _ => Image(Png) };

        Assert.Equal(Png, await NewClient(stub).DownloadPictureAsync("https://idp.example.test/me.png", null, Cancel));
    }

    [Fact]
    public async Task Something_that_is_not_an_image_is_refused()
    {
        using var stub = new StubHttpHandler { Respond = _ => Image("<svg onload=alert(1)>"u8.ToArray()) };
        using var cutShort = new StubHttpHandler { Respond = _ => Image(TestImages.Jpeg[..^20]) };

        Assert.Null(await NewClient(stub).DownloadPictureAsync("https://idp.example.test/me.svg", null, Cancel));
        Assert.Null(await NewClient(cutShort).DownloadPictureAsync("https://idp.example.test/me.jpg", null, Cancel));
        Assert.Null(await NewClient(cutShort).GetGraphPhotoAsync("synthetic-token", Cancel));
    }

    [Fact]
    public async Task Pictures_over_five_mebibytes_are_refused_whatever_the_length_header_says()
    {
        var big = new byte[AvatarFiles.MaxBytes + 1];
        Png.CopyTo(big, 0);
        using var declared = new StubHttpHandler { Respond = _ => Image(big) };
        using var chunked = new StubHttpHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(big)) } };

        Assert.Null(await NewClient(declared).DownloadPictureAsync("https://idp.example.test/big.png", null, Cancel));
        Assert.Null(await NewClient(chunked).DownloadPictureAsync("https://idp.example.test/big.png", null, Cancel));
    }

    [Fact]
    public async Task A_connection_that_breaks_mid_picture_means_no_picture()
    {
        using var stub = new StubHttpHandler { Respond = _ => Truncated(Png) };
        var http = NewClient(stub);

        Assert.Null(await http.DownloadPictureAsync("https://idp.example.test/me.png", null, Cancel));
        Assert.Null(await http.GetGraphPhotoAsync("synthetic-token", Cancel));
    }

    /// <summary>A 200 whose body ends early, the way SocketsHttpHandler reports a connection closed mid-body.</summary>
    internal static HttpResponseMessage Truncated(byte[] start) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new BreakingStream(start)) };

    private sealed class BreakingStream(byte[] start) : MemoryStream(start)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            Position < Length ? base.Read(buffer, offset, count) : throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken) : ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely."));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    [Fact]
    public async Task Redirects_are_followed_on_the_same_host_only()
    {
        using var stub = new StubHttpHandler
        {
            Respond = request => request.RequestUri!.AbsolutePath switch
            {
                "/same" => Redirect("/final.png"),
                "/elsewhere" => Redirect("https://other.example.test/final.png"),
                "/downgrade" => Redirect("http://idp.example.test/final.png"),
                _ => Image(Png),
            },
        };
        var http = NewClient(stub);

        Assert.Equal(Png, await http.DownloadPictureAsync("https://idp.example.test/same", null, Cancel));
        Assert.Null(await http.DownloadPictureAsync("https://idp.example.test/elsewhere", null, Cancel));
        Assert.Null(await http.DownloadPictureAsync("https://idp.example.test/downgrade", null, Cancel));
        Assert.DoesNotContain(stub.Requests, r => r.Uri.Host == "other.example.test" || r.Uri.Scheme == "http");
    }

    [Fact]
    public async Task The_graph_photo_is_read_with_the_access_token_and_a_missing_one_is_null()
    {
        using var stub = new StubHttpHandler { Respond = _ => Image(Png) };
        using var none = new StubHttpHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };

        Assert.Equal(Png, await NewClient(stub).GetGraphPhotoAsync("synthetic-token", Cancel));
        var request = Assert.Single(stub.Requests);
        Assert.Equal(AvatarHttp.GraphPhotoUrl, request.Uri.OriginalString);
        Assert.Equal("Bearer synthetic-token", request.Authorization);
        Assert.Null(await NewClient(none).GetGraphPhotoAsync("synthetic-token", Cancel));
    }

    [Fact]
    public async Task The_real_handler_never_connects_to_loopback_even_for_the_providers_own_host()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, ConnectCallback = AvatarHttp.ConnectAsync, UseProxy = false };
        var http = new AvatarHttp(new HttpClient(handler, disposeHandler: false) { Timeout = AvatarHttp.Timeout }, NullLogger<AvatarHttp>.Instance);

        Assert.Null(await http.DownloadPictureAsync($"https://localhost:{port}/me.png", "localhost", Cancel));
        Assert.Null(await http.DownloadPictureAsync($"https://127.0.0.1:{port}/me.png", "127.0.0.1", Cancel));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task A_connection_opened_under_one_address_policy_is_never_reused_for_the_next_request()
    {
        // A keep-alive server: with a pooling handler, the second request would reuse the first one's connection
        // and skip the address check that runs only when a connection opens.
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                _ = ServeKeepAliveAsync(await listener.AcceptTcpClientAsync(Cancel));
            }
        }, Cancel);

        // The real handler, except that it counts connections and may reach the loopback test server.
        var connects = 0;
        using var handler = AvatarHttp.CreateHandler();
        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            Interlocked.Increment(ref connects);
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        };
        using var client = new HttpClient(handler);

        for (var i = 0; i < 2; i++)
        {
            using var request = AvatarHttp.NewRequest(new Uri($"http://127.0.0.1:{port}/{i}.png"), allowPrivate: i == 0);
            using var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(2, connects);
    }

    private static async Task ServeKeepAliveAsync(System.Net.Sockets.TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buffer = new byte[4096];
            var request = new System.Text.StringBuilder();
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read == 0)
                    {
                        return;
                    }

                    request.Append(System.Text.Encoding.ASCII.GetString(buffer, 0, read));
                    while (request.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) is var end and >= 0)
                    {
                        request.Remove(0, end + 4);
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n"u8.ToArray());
                    }
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static AvatarHttp NewClient(StubHttpHandler stub) => new(new HttpClient(stub, disposeHandler: false), NullLogger<AvatarHttp>.Instance);

    internal static HttpResponseMessage Image(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };
}

/// <summary>Answers every request with <see cref="Respond"/> and remembers what was asked.</summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    public List<(Uri Uri, string? Authorization)> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
        }

        return Task.FromResult(Respond(request));
    }
}
