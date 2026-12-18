using System.Net;
using HomePort.Web.Users.Avatars;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Avatars;

public sealed class AvatarHttpTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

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

        Assert.Null(await NewClient(stub).DownloadPictureAsync("https://idp.example.test/me.svg", null, Cancel));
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
