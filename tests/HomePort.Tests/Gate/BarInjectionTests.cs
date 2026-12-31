using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace HomePort.Tests.Gate;

/// <summary>
/// A stand-in web app for the HomePort bar: HTML pages, plain or compressed whatever the browser accepts, streamed,
/// downloads, JSON and a 404. Every answer says in <c>X-Seen-Accept-Encoding</c> what the gate asked for, and each
/// <c>csp</c> query value becomes a <c>Content-Security-Policy</c> header.
/// </summary>
public sealed class HtmlBackend : IAsyncDisposable
{
    public const string Page = "<!doctype html><html><head><title>Fake app</title></head><body><p>Hello</p></body></html>";

    private readonly WebApplication _app;

    private HtmlBackend(WebApplication app) => _app = app;

    public string Url => _app.Urls.First().TrimEnd('/') + "/";

    /// <summary>Released by a test to let <c>/stream</c> send the rest of its page.</summary>
    public TaskCompletionSource StreamRest { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task<HtmlBackend> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var backend = new HtmlBackend(app);
        app.Run(backend.AnswerAsync);
        await app.StartAsync();
        return backend;
    }

    public void ResetStream() => StreamRest = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.UTF8.GetBytes(text));
        }

        return output.ToArray();
    }

    public static byte[] Brotli(string text)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest))
        {
            brotli.Write(Encoding.UTF8.GetBytes(text));
        }

        return output.ToArray();
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var response = context.Response;
        response.Headers["X-Seen-Accept-Encoding"] = context.Request.Headers.AcceptEncoding.ToString();
        response.Headers["X-Seen-Validators"] = $"{context.Request.Headers.IfNoneMatch}|{context.Request.Headers.IfModifiedSince}";
        if (context.Request.Query["csp"] is { Count: > 0 } csp)
        {
            response.Headers.ContentSecurityPolicy = csp;
        }

        response.ContentType = "text/html; charset=utf-8";
        switch (context.Request.Path.Value)
        {
            case "/gzip":
                response.Headers.ContentEncoding = "gzip";
                await WriteAsync(response, Gzip(Page));
                break;
            case "/brotli":
                response.Headers.ContentEncoding = "br";
                await WriteAsync(response, Brotli(Page));
                break;
            case "/stream":
                await response.WriteAsync("<html><body>first</bo", context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
                await StreamRest.Task.WaitAsync(TimeSpan.FromSeconds(10), context.RequestAborted);
                await response.WriteAsync("dy></html>", context.RequestAborted);
                break;
            case "/download":
                response.Headers.ContentDisposition = "attachment; filename=page.html";
                await WriteAsync(response, Encoding.UTF8.GetBytes(Page));
                break;
            case "/data":
                response.ContentType = "application/json";
                await WriteAsync(response, "{\"html\":false}"u8.ToArray());
                break;
            case "/missing":
                response.StatusCode = StatusCodes.Status404NotFound;
                await WriteAsync(response, Encoding.UTF8.GetBytes(Page));
                break;
            case "/no-transform":
                response.Headers.CacheControl = "no-transform";
                await WriteAsync(response, Encoding.UTF8.GetBytes(Page));
                break;
            case "/encoded":
                // ?type= sets the Content-Type, ?bom= starts the body with a byte order mark (utf8, utf16le, utf16be, utf32le, utf32be).
                response.ContentType = context.Request.Query["type"].ToString();
                byte[] bom = context.Request.Query["bom"].ToString() switch
                {
                    "utf8" => [0xEF, 0xBB, 0xBF],
                    "utf16le" => [0xFF, 0xFE],
                    "utf16be" => [0xFE, 0xFF],
                    "utf32le" => [0xFF, 0xFE, 0x00, 0x00],
                    "utf32be" => [0x00, 0x00, 0xFE, 0xFF],
                    _ => [],
                };
                await WriteAsync(response, [.. bom, .. Encoding.UTF8.GetBytes(Page)]);
                break;
            default:
                await WriteAsync(response, Encoding.UTF8.GetBytes(Page));
                break;
        }
    }

    private static async Task WriteAsync(HttpResponse response, byte[] body)
    {
        response.Headers.ETag = "\"v1\"";
        if (response.HttpContext.Request.Headers.IfNoneMatch == "\"v1\"")
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.Headers.AcceptRanges = "bytes";
        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// HomePort with the gate on: <c>bar.example.com</c> has the HomePort bar as a pill, <c>top.example.com</c> as a top bar
/// that pushes the page down, <c>over.example.com</c> as one that lies over it, <c>plain.example.com</c> has none. All are
/// open apps.
/// </summary>
public sealed class BarFixture : IAsyncLifetime
{
    public const string PublicUrl = "https://portal.example.com";

    public HtmlBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Backend = await HtmlBackend.StartAsync();
        Factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            await settings.SaveAsync(GateSettings.Section, gate);
            db.GatedApps.AddRange(
                new GatedApp { Host = "bar.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, PathPrefixes = ["/admin"], InjectBar = true },
                new GatedApp { Host = "top.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, PathPrefixes = ["/admin"], InjectBar = true, BarStyle = GateBarStyle.TopBar },
                new GatedApp { Host = "over.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, PathPrefixes = ["/admin"], InjectBar = true, BarStyle = GateBarStyle.TopBar, BarOverlapsPage = true },
                new GatedApp { Host = "cookie.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, HostOnlyCookie = true, InjectBar = true },
                new GatedApp { Host = "portal.example.com", PathPrefix = "/barpath", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, SameOriginConfirmed = true, InjectBar = true },
                new GatedApp { Host = "plain.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, PathPrefixes = ["/admin"] });
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public sealed class BarInjectionTests(BarFixture fixture) : IClassFixture<BarFixture>
{
    private const string Origin = "https://app.example.com";

    private static readonly string[] StyledHosts = ["bar.example.com", "top.example.com", "over.example.com"];

    // The tag bar.example.com's pages get (the test server is http).
    private string Tag => BarInjection.Tag(null, "http://bar.example.com", BarScript.Version(Route("bar.example.com")));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("default-src 'self'", true, null)]
    [InlineData("script-src 'self' 'unsafe-inline'; style-src *", true, null)]
    [InlineData("script-src https:", true, null)]
    [InlineData("script-src https://app.example.com", true, null)]
    [InlineData("script-src 'nonce-abc123' 'strict-dynamic' 'unsafe-inline'", true, "abc123")]
    [InlineData("default-src 'none'; script-src-elem 'self'", true, null)]
    [InlineData("object-src 'none'", true, null)]
    [InlineData("script-src 'nonce-a1', script-src 'nonce-b2'", false, null)]
    [InlineData("script-src 'nonce-a1' 'nonce-b2', script-src 'nonce-b2'", true, "b2")]
    [InlineData("script-src 'self' 'strict-dynamic'", false, null)]
    [InlineData("script-src 'sha256-AAAA' 'strict-dynamic'", false, null)]
    [InlineData("script-src 'sha256-AAAA'", false, null)]
    [InlineData("script-src https://cdn.example.net", false, null)]
    [InlineData("default-src 'none'", false, null)]
    [InlineData("script-src 'self', script-src 'none'", false, null)]
    public void A_same_origin_script_runs_only_where_the_pages_csp_lets_it(string? csp, bool allowed, string? nonce)
    {
        Assert.Equal(allowed, BarInjection.ScriptAllowed(csp is null ? StringValues.Empty : new StringValues(csp), Origin, out var found));
        Assert.Equal(nonce, found);
    }

    [Fact]
    public void Policies_in_separate_headers_must_all_allow_it()
    {
        Assert.False(BarInjection.ScriptAllowed(new StringValues(["script-src 'nonce-a1'", "script-src 'nonce-b2'"]), Origin, out _));
        Assert.True(BarInjection.ScriptAllowed(new StringValues(["script-src 'nonce-a1'", "default-src 'self'"]), Origin, out var nonce));
        Assert.Equal("a1", nonce);
    }

    [Fact]
    public void The_tag_carries_the_nonce_html_escaped()
    {
        Assert.Equal("<script src=\"http://bar.example.com/.homeport/bar.js?v=1a\" async></script>", BarInjection.Tag(null, "http://bar.example.com", "1a"));
        Assert.Equal("<script src=\"https://app.example.com/.homeport/bar.js?v=1a\" nonce=\"ab+c/d=\" async></script>", BarInjection.Tag("ab+c/d=", Origin, "1a"));
        Assert.Equal("<script src=\"https://app.example.com/.homeport/bar.js?v=1a\" nonce=\"a&quot;&gt;&lt;x\" async></script>", BarInjection.Tag("a\"><x", Origin, "1a"));
        Assert.Equal("<script src=\"https://a&quot;b/.homeport/bar.js?v=1a\" async></script>", BarInjection.Tag(null, "https://a\"b", "1a"));
        Assert.Equal("<script src=\"https://app.example.com/.homeport/bar.js?v=1a\" data-homeport-launcher=\"off\" async></script>", BarInjection.Tag(null, Origin, "1a", launcher: false));
    }

    [Fact]
    public async Task A_top_level_page_gets_the_tag_last_without_etag_or_length_and_the_backend_is_asked_for_identity()
    {
        using var response = await SendAsync("bar.example.com", "/page", headers: [("Accept-Encoding", "gzip, br")]);

        // Before the body is read: HttpClient fills in a length of its own once it has the whole body.
        Assert.Null(response.Content.Headers.ContentLength);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HtmlBackend.Page + Tag, await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("injected", Header(response, BarInjection.StatusHeader));
        Assert.Equal("identity", Header(response, "X-Seen-Accept-Encoding"));
        Assert.Null(response.Headers.ETag);
        Assert.Empty(response.Headers.AcceptRanges);
        Assert.Contains("Sec-Fetch-Dest", response.Headers.Vary);
        // A no-transform request gets the page unchanged, so caches keep that variant apart too.
        Assert.Contains("Cache-Control", response.Headers.Vary);
    }

    [Theory]
    [InlineData("/gzip")]
    [InlineData("/brotli")]
    public async Task A_page_compressed_anyway_is_decoded_before_the_tag_is_added(string path)
    {
        using var response = await SendAsync("bar.example.com", path, headers: [("Accept-Encoding", "gzip, br")]);

        Assert.Null(response.Content.Headers.ContentLength);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(HtmlBackend.Page + Tag, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task A_streamed_page_flows_through_as_it_arrives_with_the_tag_after_its_end()
    {
        fixture.Backend.ResetStream();
        using var request = Request("bar.example.com", "/stream");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        await using var body = await response.Content.ReadAsStreamAsync(Cancel);

        // The first part arrives while the backend still holds the rest back: nothing waits for the whole page.
        var received = new StringBuilder();
        var buffer = new byte[1024];
        while (!received.ToString().Contains("</bo", StringComparison.Ordinal))
        {
            var read = await body.ReadAsync(buffer, Cancel);
            Assert.NotEqual(0, read);
            received.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }

        fixture.Backend.StreamRest.SetResult();
        using var reader = new StreamReader(body);
        received.Append(await reader.ReadToEndAsync(Cancel));

        Assert.Equal("<html><body>first</body></html>" + Tag, received.ToString());
    }

    [Fact]
    public async Task The_tag_reuses_the_pages_nonce_and_the_csp_is_left_as_it_was()
    {
        const string csp = "script-src 'nonce-r4nd0m' 'strict-dynamic'; object-src 'none'";
        using var response = await SendAsync("bar.example.com", "/page?csp=" + Uri.EscapeDataString(csp));

        Assert.EndsWith(BarInjection.Tag("r4nd0m", "http://bar.example.com", BarScript.Version(Route("bar.example.com"))), await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(csp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task A_page_whose_csp_wouldnt_run_it_is_left_alone_and_says_so()
    {
        const string csp = "script-src 'sha256-AAAA' 'strict-dynamic'";
        using var response = await SendAsync("bar.example.com", "/page?csp=" + Uri.EscapeDataString(csp));

        Assert.Equal(HtmlBackend.Page, await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("skipped-csp", Header(response, BarInjection.StatusHeader));
        Assert.Equal("\"v1\"", response.Headers.ETag?.Tag);
    }

    [Theory]
    [InlineData("GET", "/page", "iframe", null)]
    [InlineData("GET", "/page", null, null)]
    [InlineData("GET", "/page", "document", "bytes=0-10")]
    [InlineData("HEAD", "/page", "document", null)]
    [InlineData("GET", "/download", "document", null)]
    [InlineData("GET", "/data", "document", null)]
    [InlineData("GET", "/missing", "document", null)]
    [InlineData("GET", "/gzip", "iframe", null)]
    public async Task Anything_but_a_top_level_html_page_passes_unchanged(string method, string path, string? dest, string? range)
    {
        List<(string, string)> headers = [("Accept-Encoding", "gzip, br")];
        if (range is not null)
        {
            headers.Add(("Range", range));
        }

        using var direct = await DirectAsync(path, method);
        using var response = await SendAsync("bar.example.com", path, method, dest, [.. headers]);

        await AssertPassedThroughAsync(direct, response);
        // A top-level page request asks for an uncompressed answer before the gate knows what it gets back.
        var candidate = method == "GET" && dest == "document" && range is null;
        Assert.Equal(candidate ? "identity" : "gzip, br", Header(response, "X-Seen-Accept-Encoding"));
    }

    [Theory]
    [InlineData("text/html; charset=\"UTF-16\"", "", "skipped-charset")]
    [InlineData("text/html; charset=utf-32le", "", "skipped-charset")]
    [InlineData("text/html; charset=utf-8", "utf16le", "skipped-charset")]
    [InlineData("text/html; charset=utf-8", "utf16be", "skipped-charset")]
    [InlineData("text/html", "utf16le", "skipped-charset")]
    [InlineData("text/html", "utf32le", "skipped-charset")]
    [InlineData("text/html", "utf32be", "skipped-charset")]
    // The Encoding Standard's other names for UTF-16.
    [InlineData("text/html; charset=unicodeFEFF", "", "skipped-charset")]
    [InlineData("text/html; charset=unicodefffe", "", "skipped-charset")]
    [InlineData("text/html; charset=csUnicode", "", "skipped-charset")]
    [InlineData("text/html; charset=ISO-10646-UCS-2", "", "skipped-charset")]
    [InlineData("text/html; charset=\"utf-8\"", "", "injected")]
    [InlineData("text/html; charset=utf-8", "utf8", "injected")]
    public async Task Only_pages_in_an_ascii_compatible_encoding_get_the_tag(string type, string bom, string status)
    {
        var path = $"/encoded?type={Uri.EscapeDataString(type)}&bom={bom}";
        using var direct = await DirectAsync(path);
        var original = await direct.Content.ReadAsByteArrayAsync(Cancel);

        using var response = await SendAsync("bar.example.com", path);
        var body = await response.Content.ReadAsByteArrayAsync(Cancel);

        Assert.Equal(status, Header(response, BarInjection.StatusHeader));
        Assert.Equal(status == "injected" ? [.. original, .. Encoding.UTF8.GetBytes(Tag)] : original, body);
    }

    [Fact]
    public async Task A_top_level_page_is_fetched_whole_even_when_the_browser_has_a_copy()
    {
        using var response = await SendAsync("bar.example.com", "/page",
            headers: [("If-None-Match", "\"v1\""), ("If-Modified-Since", "Sat, 19 Dec 2026 01:00:00 GMT")]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("|", Header(response, "X-Seen-Validators"));
        Assert.Equal(HtmlBackend.Page + Tag, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task A_304_keeps_frames_and_top_level_pages_apart_in_caches()
    {
        using var framed = await SendAsync("bar.example.com", "/page", dest: "iframe", headers: [("If-None-Match", "\"v1\"")]);
        using var plain = await SendAsync("plain.example.com", "/page", dest: "iframe", headers: [("If-None-Match", "\"v1\"")]);

        Assert.Equal(HttpStatusCode.NotModified, framed.StatusCode);
        Assert.Equal("\"v1\"|", Header(framed, "X-Seen-Validators"));
        Assert.Contains("Sec-Fetch-Dest", framed.Headers.Vary);
        Assert.Contains("Cache-Control", framed.Headers.Vary);
        Assert.Equal(HttpStatusCode.NotModified, plain.StatusCode);
        Assert.DoesNotContain("Sec-Fetch-Dest", plain.Headers.Vary);
        Assert.DoesNotContain("Cache-Control", plain.Headers.Vary);
    }

    [Fact]
    public async Task A_request_that_asks_not_to_be_transformed_gets_the_page_untouched()
    {
        using var direct = await DirectAsync("/gzip");
        using var response = await SendAsync("bar.example.com", "/gzip", headers: [("Accept-Encoding", "gzip, br"), ("Cache-Control", "max-age=0, no-transform")]);

        Assert.Equal(response.Content.Headers.ContentLength, direct.Content.Headers.ContentLength);
        Assert.Equal(await direct.Content.ReadAsByteArrayAsync(Cancel), await response.Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal("skipped-no-transform", Header(response, BarInjection.StatusHeader));
        Assert.Contains("Cache-Control", response.Headers.Vary);
        Assert.Equal("gzip, br", Header(response, "X-Seen-Accept-Encoding"));
        Assert.Equal("\"v1\"", response.Headers.ETag?.Tag);
    }

    [Fact]
    public async Task A_page_that_asks_not_to_be_transformed_is_left_alone()
    {
        using var response = await SendAsync("bar.example.com", "/no-transform");

        Assert.Equal(HtmlBackend.Page, await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("skipped-no-transform", Header(response, BarInjection.StatusHeader));
    }

    [Theory]
    [InlineData("/page")]
    [InlineData("/gzip")]
    [InlineData("/brotli")]
    [InlineData("/download")]
    public async Task With_the_button_off_every_answer_is_the_backends_byte_for_byte(string path)
    {
        using var direct = await DirectAsync(path);
        using var response = await SendAsync("plain.example.com", path, headers: [("Accept-Encoding", "gzip, br")]);

        await AssertPassedThroughAsync(direct, response);
        Assert.Equal("gzip, br", Header(response, "X-Seen-Accept-Encoding"));
        Assert.DoesNotContain("Sec-Fetch-Dest", response.Headers.Vary);
    }

    [Fact]
    public async Task The_script_is_served_only_on_hosts_with_the_bar_and_holds_no_user_data()
    {
        var user = await fixture.Factory.AddUserAsync("bar-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        var session = await SessionCookieAsync(user);

        using var anonymous = await SendAsync("bar.example.com", BarScript.Path, dest: "script");
        using var signedIn = await SendAsync("bar.example.com", BarScript.Path, dest: "script", headers: [("Cookie", session)]);
        using var plain = await SendAsync("plain.example.com", BarScript.Path, dest: "script");
        var script = await anonymous.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.Equal("text/javascript; charset=utf-8", anonymous.Content.Headers.ContentType?.ToString());
        Assert.Equal("nosniff", Header(anonymous, "X-Content-Type-Options"));
        Assert.Contains(
            "{\"portal\":\"https://portal.example.com/\",\"app\":\"bar.example.com\",\"name\":\"Bar\",\"style\":\"pill\",\"pushDown\":true," +
            "\"apps\":\"https://portal.example.com/api/bar/apps?host=bar.example.com\",\"account\":\"https://portal.example.com/account\"," +
            "\"theme\":\"https://portal.example.com/api/bar/theme?host=bar.example.com\",\"signOut\":\"https://portal.example.com/signout\"," +
            "\"profile\":\"http://bar.example.com/.homeport/bar-profile\"}",
            script, StringComparison.Ordinal);
        Assert.Equal(script, await signedIn.Content.ReadAsStringAsync(Cancel));
        Assert.DoesNotContain(user.Username, script, StringComparison.Ordinal);
        Assert.False(signedIn.Headers.Contains("Set-Cookie"));
        Assert.Equal(HttpStatusCode.NotFound, plain.StatusCode);
    }

    [Theory]
    [InlineData("bar.example.com", "\"style\":\"pill\",\"pushDown\":true")]
    [InlineData("top.example.com", "\"style\":\"top\",\"pushDown\":true")]
    [InlineData("over.example.com", "\"style\":\"top\",\"pushDown\":false")]
    public async Task Each_style_is_injected_with_its_own_settings_and_version(string host, string settings)
    {
        using var page = await SendAsync(host, "/page");
        var tag = BarInjection.Tag(null, $"http://{host}", BarScript.Version(Route(host)));
        using var script = await SendAsync(host, BarScript.Path, dest: "script");

        Assert.Equal("injected", Header(page, BarInjection.StatusHeader));
        Assert.Equal(HtmlBackend.Page + tag, await page.Content.ReadAsStringAsync(Cancel));
        Assert.Contains(settings, await script.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        // A style change is a new script address, so it shows at once despite the hour of caching.
        Assert.Equal(3, StyledHosts.Select(h => BarScript.Version(Route(h))).Distinct().Count());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("script-src 'self'", true)]
    [InlineData("default-src 'self'", false)]
    [InlineData("default-src 'self'; connect-src 'self' https://portal.example.com", true)]
    [InlineData("connect-src 'self'", false)]
    [InlineData("connect-src https:", true)]
    [InlineData("connect-src http:", true)]
    [InlineData("connect-src *", true)]
    [InlineData("connect-src https://*.example.com", true)]
    [InlineData("connect-src https://*", true)]
    [InlineData("connect-src https://*:*", true)]
    [InlineData("connect-src http://*", false)]
    [InlineData("connect-src *.example.com", true)]
    [InlineData("connect-src portal.example.com", true)]
    [InlineData("connect-src https://portal.example.com/api/", true)]
    [InlineData("connect-src https://portal.example.com/api/bar/apps", true)]
    [InlineData("connect-src https://portal.example.com/other/", false)]
    [InlineData("connect-src https://portal.example.com:8443", false)]
    [InlineData("connect-src http://portal.example.com", true)]
    [InlineData("connect-src wss://portal.example.com", false)]
    [InlineData("connect-src 'none'", false)]
    [InlineData("connect-src https:, connect-src 'self'", false)]
    public void The_launcher_needs_the_pages_csp_to_allow_fetching_from_homeport(string? csp, bool allowed) =>
        Assert.Equal(allowed, BarInjection.ConnectAllowed(csp is null ? StringValues.Empty : new StringValues(csp), "https://portal.example.com/api/bar/apps", Origin));

    [Fact]
    public async Task A_page_that_may_not_fetch_from_homeport_gets_the_bar_without_its_launcher()
    {
        const string csp = "default-src 'self'";
        using var response = await SendAsync("bar.example.com", "/page?csp=" + Uri.EscapeDataString(csp));

        Assert.Equal("injected-no-launcher", Header(response, BarInjection.StatusHeader));
        Assert.EndsWith(BarInjection.Tag(null, "http://bar.example.com", BarScript.Version(Route("bar.example.com")), launcher: false),
            await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(csp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public void The_script_reads_no_cookies_and_only_talks_to_homeports_bar_api()
    {
        var script = BarScript.Build(new BarScript.BarConfig("https://portal.example.com/", "a.example.com", "A", "pill", true,
            "https://portal.example.com/api/bar/apps?host=a.example.com", "https://portal.example.com/account", "https://portal.example.com/api/bar/theme?host=a.example.com",
            "https://portal.example.com/signout"));

        Assert.DoesNotMatch(@"\.cookie\b|cookieStore", script);
        Assert.DoesNotContain("XMLHttpRequest", script, StringComparison.Ordinal);
        Assert.DoesNotContain("sendBeacon", script, StringComparison.Ordinal);
        Assert.DoesNotContain("WebSocket", script, StringComparison.Ordinal);
        Assert.DoesNotContain("postMessage", script, StringComparison.Ordinal);
        // Only the theme outlives the browser tab in the app's storage; the picture and settings link stay with the tab.
        Assert.Equal(
            System.Text.RegularExpressions.Regex.Count(script, "localStorage"),
            System.Text.RegularExpressions.Regex.Count(script, @"\('localStorage', 'theme'"));
        Assert.DoesNotContain("innerHTML", script, StringComparison.Ordinal);
        Assert.DoesNotContain("<iframe", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Authorization", script, StringComparison.OrdinalIgnoreCase);
        // Two requests, the app list (or same-origin profile when the CSP forbids it) and the theme choice.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(script, @"\bfetch\("));
        Assert.Contains("const source = launcherOn ? config.apps : config.profile", script, StringComparison.Ordinal);
        Assert.Contains("fetch(source, { credentials: 'include', cache: 'no-store', mode: launcherOn ? 'cors' : 'same-origin', redirect: 'error' })", script, StringComparison.Ordinal);
        Assert.Contains("fetch(`${config.theme}&theme=${choice}`, { method: 'POST', credentials: 'include', mode: 'cors', cache: 'no-store', redirect: 'error' })", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_origin_profile_refuses_other_sites_and_never_exposes_a_guest_picture()
    {
        using var guest = await SendAsync("bar.example.com", BarProfile.ProfilePath, dest: "empty");
        using var json = JsonDocument.Parse(await guest.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("signedIn").ValueKind);
        Assert.EndsWith("/.homeport/bar-signin", json.RootElement.GetProperty("signInUrl").GetString(), StringComparison.Ordinal);
        Assert.False(json.RootElement.TryGetProperty("admin", out _));
        Assert.False(json.RootElement.TryGetProperty("avatar", out _));

        using var denied = await SendAsync("bar.example.com", BarProfile.ProfilePath, dest: "empty",
            headers: [("Origin", "https://evil.example"), ("Sec-Fetch-Site", "cross-site")]);
        using var sameSite = await SendAsync("bar.example.com", BarProfile.SignInPath, dest: "empty",
            headers: [("Sec-Fetch-Site", "same-site")]);
        using var image = await SendAsync("bar.example.com", "/.homeport/bar-avatar", dest: "image");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, sameSite.StatusCode);
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal(HttpStatusCode.NotFound, image.StatusCode);
    }

    [Fact]
    public async Task A_rejected_host_only_cookie_still_restarts_the_handshake_on_an_open_app()
    {
        using var response = await SendAsync("cookie.example.com", BarProfile.ProfilePath, dest: "empty",
            headers: [("Cookie", "__Host-homeport_gate=invalid")]);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("http://cookie.example.com/.homeport/bar-signin", json.RootElement.GetProperty("signInUrl").GetString());
        Assert.False(json.RootElement.GetProperty("signedIn").GetBoolean());
    }

    [Fact]
    public async Task The_strict_csp_profile_uses_the_request_origin_and_resolves_the_portal_avatar()
    {
        var route = Route("portal.example.com");
        var script = BarScript.Build(BarFixture.PublicUrl, route, "https://alias.example.com/barpath");
        Assert.Contains("\"profile\":\"https://alias.example.com/barpath/.homeport/bar-profile\"", script, StringComparison.Ordinal);
        using var actual = await SendAsync("portal.example.com", "/barpath" + BarScript.Path, dest: "script");
        Assert.Contains("\"profile\":\"http://portal.example.com/barpath/.homeport/bar-profile\"", await actual.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        var user = await fixture.Factory.AddUserAsync("bar-avatar-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await fixture.Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == user.Id, Cancel)).Image = "/images/old-avatar.png";
            await db.SaveChangesAsync(Cancel);
        });
        using var response = await SendAsync("portal.example.com", "/barpath" + BarProfile.ProfilePath, dest: "empty",
            headers: [("Cookie", await SessionCookieAsync(user))]);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("https://portal.example.com/images/old-avatar.png", json.RootElement.GetProperty("avatar").GetString());
    }

    [Fact]
    public void The_scripts_configuration_is_json_encoded()
    {
        const string hostile = "</script><script>alert(1)</script>'\u2028";
        var script = BarScript.Build(new BarScript.BarConfig("https://portal.example.com/", hostile, hostile, "pill", true, hostile, hostile, hostile, hostile));

        Assert.DoesNotContain("</script>", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\\u003C/script\\u003E", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__HOMEPORT_BAR_CONFIG__", script, StringComparison.Ordinal);
        Assert.DoesNotContain('\u2028', script);
    }

    [Theory]
    [InlineData("jellyfin.example.com", "Jellyfin")]
    [InlineData("home-assistant.example.com", "Home Assistant")]
    [InlineData("my_app.lan", "My App")]
    public void The_top_bar_names_the_app_after_its_host(string host, string name) => Assert.Equal(name, BarScript.AppName(host));

    // ---- The launcher's app list (/api/bar/apps) ------------------------------------------------------------------

    [Theory]
    [InlineData(null, "bar.example.com")]
    [InlineData("https://evil.example.net", "bar.example.com")]
    [InlineData("https://plain.example.com", "plain.example.com")]
    [InlineData("http://bar.example.com", "bar.example.com")]
    [InlineData("https://bar.example.com:8443", "bar.example.com")]
    [InlineData("https://bar.example.com/", "bar.example.com")]
    [InlineData("https://bar.example.com", "top.example.com")]
    [InlineData("null", "bar.example.com")]
    public async Task Only_a_bar_enabled_apps_own_origin_may_read_the_app_list(string? origin, string host)
    {
        var user = await fixture.Factory.AddUserAsync("bar-cors-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        using var response = await AppsAsync(origin, host, await SessionCookieAsync(user));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        Assert.Equal("", await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task Signed_out_the_list_is_only_a_sign_in_link()
    {
        using var response = await AppsAsync("https://bar.example.com", "bar.example.com", cookie: null);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://bar.example.com", Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("true", Header(response, "Access-Control-Allow-Credentials"));
        Assert.Contains("Origin", response.Headers.Vary);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(["signedIn", "signInUrl", "theme"], json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.False(json.RootElement.GetProperty("signedIn").GetBoolean());
        Assert.Equal("https://portal.example.com/signin?rd=https%3A%2F%2Fbar.example.com%2F", json.RootElement.GetProperty("signInUrl").GetString());
    }

    [Fact]
    public async Task Signed_in_the_list_is_exactly_the_callers_portal_menu()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        await fixture.Factory.UpdateAsync(async db =>
        {
            db.Categories.Add(new Category { CategoryId = 70, Name = "Media " + suffix, Order = 1 });
            db.Tabs.AddRange(
                new Tab { Name = "Frame " + suffix, Url = "https://frame.example.test/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User, CategoryId = 70, Order = 1 },
                new Tab { Name = "Window " + suffix, Url = "https://window.example.test/", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 2 },
                new Tab { Name = "Here " + suffix, Url = "https://bar.example.com/web/", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User, CategoryId = 70, Order = 3 },
                new Tab { Name = "Admins " + suffix, Url = "https://admins.example.test/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.Admin, Order = 4 },
                new Tab { Name = "Off " + suffix, Url = "https://off.example.test/", Type = TabType.Iframe, Enabled = false, GroupId = GroupLevels.User, Order = 5 },
                new Tab { Name = "Docked " + suffix, Url = "https://docked.example.test/page", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 6 });
            await db.SaveChangesAsync(Cancel);
            // An app docked in another tab: a link that opens it outside that tab says so.
            await new SettingsStore(db, TimeProvider.System).SaveAsync(Web.Dock.DockApps.Section,
                new Web.Dock.DockApps { Apps = { [int.MaxValue] = new() { Origin = "https://docked.example.test" } } }, Cancel);
        });
        var user = await fixture.Factory.AddUserAsync("bar-list-" + suffix, GroupLevels.User);

        using var response = await AppsAsync("https://bar.example.com", "bar.example.com", await SessionCookieAsync(user));
        var body = await response.Content.ReadAsStringAsync(Cancel);
        using var json = JsonDocument.Parse(body);
        var apps = json.RootElement.GetProperty("groups").EnumerateArray()
            .SelectMany(group => group.GetProperty("apps").EnumerateArray().Select(app => (Heading: group.GetProperty("heading").GetString(), App: app)))
            .Where(entry => entry.App.GetProperty("name").GetString()!.EndsWith(suffix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.App.GetProperty("name").GetString()!, entry => entry);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["signedIn", "portal", "account", "groups", "theme", "avatar", "admin", "here"], json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("here").ValueKind);
        Assert.Equal("system", json.RootElement.GetProperty("theme").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("admin").ValueKind);
        Assert.Equal(["Docked " + suffix, "Frame " + suffix, "Here " + suffix, "Window " + suffix], apps.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("portal", $"https://portal.example.com/tab/Frame%20{suffix}"), Opens(apps["Frame " + suffix].App));
        Assert.Equal(("new-window", "https://window.example.test/"), Opens(apps["Window " + suffix].App));
        Assert.Equal(("new-window", "https://docked.example.test/page?dock_standalone=1"), Opens(apps["Docked " + suffix].App));
        Assert.Equal(("this-window", "https://bar.example.com/web/"), Opens(apps["Here " + suffix].App));
        Assert.Equal("Media " + suffix, apps["Frame " + suffix].Heading);
        Assert.True(apps["Here " + suffix].App.GetProperty("current").GetBoolean());
        Assert.False(apps["Frame " + suffix].App.GetProperty("current").GetBoolean());
        Assert.StartsWith("https://", apps["Frame " + suffix].App.GetProperty("icon").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(user.Username, body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session", body, StringComparison.OrdinalIgnoreCase);

        static (string?, string?) Opens(JsonElement app) => (app.GetProperty("opens").GetString(), app.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Tab_addresses_with_variables_never_leave_homeport_filled_in()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        await fixture.Factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(
                new Tab { Name = "Files " + suffix, Url = "https://files.example.test/home/{username}/{email}", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 1 },
                new Tab { Name = "Comics " + suffix, Url = "https://komga.example.test/?token={komga}&g={group_id}", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User, Order = 2 },
                new Tab { Name = "Plain " + suffix, Url = "https://plain.example.test/x", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 3 });
            await db.SaveChangesAsync(Cancel);
        });
        var user = await fixture.Factory.AddUserAsync("bar-vars-" + suffix, GroupLevels.User);
        var cookie = await SessionCookieAsync(user) + "; komga_token=k0mga-s3cret";

        using var response = await AppsAsync("https://bar.example.com", "bar.example.com", cookie);
        var body = await response.Content.ReadAsStringAsync(Cancel);
        using var json = JsonDocument.Parse(body);
        var apps = json.RootElement.GetProperty("groups").EnumerateArray().SelectMany(group => group.GetProperty("apps").EnumerateArray())
            .ToDictionary(app => app.GetProperty("name").GetString()!, app => (Url: app.GetProperty("url").GetString(), Opens: app.GetProperty("opens").GetString()));

        Assert.DoesNotContain(user.Username, body, StringComparison.Ordinal);
        Assert.DoesNotContain("k0mga-s3cret", body, StringComparison.Ordinal);
        // HomePort's tab route fills the variables in on HomePort's side when the tile is opened.
        Assert.Equal(($"https://portal.example.com/tab/Files%20{suffix}", "new-window"), apps["Files " + suffix]);
        Assert.Equal(($"https://portal.example.com/tab/Comics%20{suffix}", "this-window"), apps["Comics " + suffix]);
        Assert.Equal(("https://plain.example.test/x", "new-window"), apps["Plain " + suffix]);
    }

    [Fact]
    public async Task The_list_brings_homeports_theme_the_picture_the_settings_link_and_font_icons_as_outlines()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        await fixture.Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Gear " + suffix, Url = "https://gear.example.test/", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Image = "fontawesome::cog", Order = 1 });
            await db.SaveChangesAsync(Cancel);
        });
        var admin = await fixture.Factory.AddUserAsync("bar-admin-" + suffix, GroupLevels.CoAdmin);
        await fixture.Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == admin.Id, Cancel)).Image = "https://pictures.example.test/me.png";
            await db.SaveChangesAsync(Cancel);
        });

        using var response = await AppsAsync("https://bar.example.com", "bar.example.com", await SessionCookieAsync(admin) + "; homeport_theme=dark");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        var gear = json.RootElement.GetProperty("groups").EnumerateArray().SelectMany(group => group.GetProperty("apps").EnumerateArray())
            .Single(app => app.GetProperty("name").GetString() == "Gear " + suffix);

        Assert.Equal("dark", json.RootElement.GetProperty("theme").GetString());
        Assert.Equal("https://pictures.example.test/me.png", json.RootElement.GetProperty("avatar").GetString());
        Assert.Equal("https://portal.example.com/admin", json.RootElement.GetProperty("admin").GetString());
        // The app's page has none of HomePort's icon fonts: the glyph comes as its outline, for the bar to draw.
        Assert.Equal(JsonValueKind.Null, gear.GetProperty("icon").ValueKind);
        Assert.Matches("^m[-0-9 ]", gear.GetProperty("glyph").GetString());
    }

    [Theory]
    [InlineData("https://bar.example.com", "dark", HttpStatusCode.NoContent)]
    [InlineData("https://bar.example.com", "purple", HttpStatusCode.BadRequest)]
    [InlineData("https://evil.example.net", "dark", HttpStatusCode.Forbidden)]
    [InlineData(null, "dark", HttpStatusCode.Forbidden)]
    [InlineData("https://plain.example.com", "dark", HttpStatusCode.Forbidden)]
    public async Task Only_a_bar_enabled_apps_page_may_set_homeports_theme(string? origin, string theme, HttpStatusCode status)
    {
        var host = origin is null ? "bar.example.com" : new Uri(origin).Host;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{BarApps.ThemePath}?host={host}&theme={theme}", UriKind.Relative));
        request.Headers.Host = "portal.example.com";
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        using var response = await fixture.Client.SendAsync(request, Cancel);

        Assert.Equal(status, response.StatusCode);
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
        if (status == HttpStatusCode.NoContent)
        {
            Assert.StartsWith("homeport_theme=dark;", Assert.Single(cookies), StringComparison.Ordinal);
            Assert.Equal(origin, Header(response, "Access-Control-Allow-Origin"));
            Assert.Equal("true", Header(response, "Access-Control-Allow-Credentials"));
        }
        else
        {
            Assert.Empty(cookies);
        }
    }

    [Fact]
    public async Task A_gated_apps_own_host_answers_homeports_probe_so_its_address_can_be_checked_again()
    {
        var probes = fixture.Factory.Services.GetRequiredService<WildcardProbes>();
        var (nonce, secret) = probes.Start();
        try
        {
            using var answer = await SendAsync("bar.example.com", WildcardProbe.PathPrefix + nonce, dest: null);
            using var unknown = await SendAsync("bar.example.com", WildcardProbe.PathPrefix + "0000", dest: null);

            Assert.Equal(secret, await answer.Content.ReadAsStringAsync(Cancel));
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Null(Header(unknown, "X-Seen-Accept-Encoding"));
        }
        finally
        {
            probes.Finish(nonce);
        }
    }

    private async Task<HttpResponseMessage> AppsAsync(string? origin, string host, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{BarApps.Path}?host={host}", UriKind.Relative));
        request.Headers.Host = "portal.example.com";
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        var response = await fixture.Client.SendAsync(request, Cancel);
        await response.Content.LoadIntoBufferAsync(Cancel);
        return response;
    }

    private async Task<string> SessionCookieAsync(User user)
    {
        using var signIn = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        return SigninFixture.OverHttps(SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
    }

    private GateRoute Route(string host) =>
        fixture.Factory.Services.GetRequiredService<GateConfig>().Routes.Single(route => route.Host == host);
    private static async Task AssertPassedThroughAsync(HttpResponseMessage direct, HttpResponseMessage response)
    {
        Assert.Equal(direct.StatusCode, response.StatusCode);
        Assert.Equal(direct.Content.Headers.ContentLength, response.Content.Headers.ContentLength);
        Assert.Equal(await direct.Content.ReadAsByteArrayAsync(Cancel), await response.Content.ReadAsByteArrayAsync(Cancel));
        Assert.False(response.Headers.Contains(BarInjection.StatusHeader));
        Assert.Equal(direct.Headers.ETag, response.Headers.ETag);
        Assert.Equal(direct.Content.Headers.ContentEncoding, response.Content.Headers.ContentEncoding);
        Assert.Equal(direct.Headers.AcceptRanges, response.Headers.AcceptRanges);
    }

    private async Task<HttpResponseMessage> DirectAsync(string path, string method = "GET")
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(new Uri(fixture.Backend.Url), path));
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, br");
        var response = await http.SendAsync(request, Cancel);
        await response.Content.LoadIntoBufferAsync(Cancel);
        return response;
    }

    private Task<HttpResponseMessage> SendAsync(string host, string path, string method = "GET", string? dest = "document", params (string Name, string Value)[] headers)
    {
        var request = Request(host, path, method, dest);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return SendAndDisposeAsync(request);
    }

    private async Task<HttpResponseMessage> SendAndDisposeAsync(HttpRequestMessage request)
    {
        using (request)
        {
            // Headers first, so a test can look at them before HttpClient buffers the body (and computes a length).
            return await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        }
    }

    private static HttpRequestMessage Request(string host, string path, string method = "GET", string? dest = "document")
    {
        var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd("text/html");
        if (dest is not null)
        {
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", dest);
        }

        return request;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(", ", values) : null;
}

/// <summary>The settings around the HomePort bar: the gated app's choice, and tabs that open in the portal's own window.</summary>
public sealed class BarSettingsTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public BarSettingsTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Turning_the_button_on_is_audited_and_reaches_the_gate()
    {
        var admin = await _factory.AddUserAsync("bar-admin-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = new HomePort.Web.Hosting.HomePortOptions { PublicUrl = "https://portal.example.com" };
        var form = new GateAppForm { Host = "button.example.com", BackendUrl = "http://192.168.1.10:8989" };
        Assert.Null(await ChangeAsync(db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done)));
        var id = await QueryAsync(db => db.GatedApps.Where(a => a.Host == "button.example.com").Select(a => a.Id).SingleAsync(Cancel));
        Assert.False(await QueryAsync(db => db.GatedApps.Where(a => a.Id == id).Select(a => a.InjectBar).SingleAsync(Cancel)));

        form.Id = id;
        form.InjectBar = true;
        Assert.Null(await ChangeAsync(db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done)));

        var audit = await QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == "gate.app.update").OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Contains("InjectBar", audit[^1], StringComparison.Ordinal);
        Assert.True(GateConfig.ToRoute(await QueryAsync(db => db.GatedApps.SingleAsync(a => a.Id == id, Cancel)), [], null, [], 1)!.InjectBar);
        Assert.True(GateAdmin.ToForm(await QueryAsync(db => db.GatedApps.SingleAsync(a => a.Id == id, Cancel)), new HashSet<int>(), new HashSet<int>()).InjectBar);
    }

    [Fact]
    public async Task Choosing_the_top_bar_is_audited_and_reaches_the_gate()
    {
        var admin = await _factory.AddUserAsync("bar-style-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = new HomePort.Web.Hosting.HomePortOptions { PublicUrl = "https://portal.example.com" };
        var form = new GateAppForm { Host = "style.example.com", BackendUrl = "http://192.168.1.10:8989", Bar = GateBarChoice.Pill };
        Assert.Null(await ChangeAsync(db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done)));
        form.Id = await QueryAsync(db => db.GatedApps.Where(a => a.Host == "style.example.com").Select(a => a.Id).SingleAsync(Cancel));

        form.Bar = GateBarChoice.TopBar;
        form.BarPushDown = false;
        Assert.Null(await ChangeAsync(db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done)));

        var app = await QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Id == form.Id, Cancel));
        var audit = await QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == "gate.app.update").OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Contains("BarStyle (Pill -> TopBar)", audit[^1], StringComparison.Ordinal);
        Assert.Contains("BarOverlapsPage", audit[^1], StringComparison.Ordinal);
        Assert.True(app is { InjectBar: true, BarStyle: GateBarStyle.TopBar, BarOverlapsPage: true });
        Assert.True(GateConfig.ToRoute(app, [], null, [], 1) is { InjectBar: true, BarStyle: GateBarStyle.TopBar, BarOverlapsPage: true });

        // Off keeps the style, so turning the bar on again brings back the top bar.
        form.Bar = GateBarChoice.Off;
        Assert.Equal(GateBarStyle.TopBar, form.BarStyle);
        Assert.False(form.InjectBar);
    }

    [Fact]
    public void An_app_from_before_the_styles_is_a_pill_that_pushes_nothing()
    {
        // A row saved before the bar had styles: only InjectBar, the new columns at their defaults.
        var old = new GatedApp { Id = 5, Host = "old.example.com", BackendUrl = "http://192.168.1.10/", InjectBar = true };

        var form = GateAdmin.ToForm(old, new HashSet<int>(), new HashSet<int>());

        Assert.Equal(GateBarChoice.Pill, form.Bar);
        Assert.True(form.BarPushDown);
        Assert.True(GateConfig.ToRoute(old, [], null, [], 1) is { InjectBar: true, BarStyle: GateBarStyle.Pill, BarOverlapsPage: false });
    }

    [Fact]
    public async Task An_import_in_the_existing_format_keeps_the_apps_bar()
    {
        var admin = await _factory.AddUserAsync("bar-import-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = new HomePort.Web.Hosting.HomePortOptions { PublicUrl = "https://portal.example.com" };
        await _factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "import-bar.example.com", BackendUrl = "http://192.168.1.11/", InjectBar = true, BarStyle = GateBarStyle.TopBar, BarOverlapsPage = true });
            await db.SaveChangesAsync(Cancel);
        });
        const string file = """{ "format": "homeport-gate/1", "apps": [ { "host": "import-bar.example.com", "upstream": "http://192.168.1.12:80", "mode": "lan" } ] }""";

        var error = await ChangeAsync(async db => (await GateImport.ImportAsync(db, caller, TimeProvider.System, options, file, Confirmed.Done)).Error);

        Assert.Null(error);
        var app = await QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == "import-bar.example.com", Cancel));
        Assert.Equal("http://192.168.1.12/", app.BackendUrl);
        Assert.True(app is { InjectBar: true, BarStyle: GateBarStyle.TopBar, BarOverlapsPage: true });
    }
    [Fact]
    public async Task A_same_window_tab_is_a_plain_link_in_the_portal_and_still_type_2_for_organizr_clients()
    {
        var tab = new Tab { Name = "Same Window App", Url = "https://same-window.example.test/", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User, Order = 1 };
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
        });
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("bar-user-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("bar-co-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.CoAdmin));

        var html = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var compat = await coAdmin.GetStringAsync(new Uri($"/api/v2/tabs/{tab.Id}", UriKind.Relative), Cancel);

        Assert.Contains("href=\"https://same-window.example.test/\" rel=\"noopener\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"https://same-window.example.test/\" target=\"_blank\"", html, StringComparison.Ordinal);
        Assert.Contains("\"type\":2", compat, StringComparison.Ordinal);
        Assert.DoesNotContain("\"samewindow\":", compat, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"same_window\":", compat, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<AdminError?> ChangeAsync(Func<HomePortDb, Task<AdminError?>> change)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        return await AdminWrite.RunAsync(db, () => change(db), Cancel);
    }

    private async Task<T> QueryAsync<T>(Func<HomePortDb, Task<T>> query)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }
}