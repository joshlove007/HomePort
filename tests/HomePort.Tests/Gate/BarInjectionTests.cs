using System.IO.Compression;
using System.Net;
using System.Text;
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
/// A stand-in web app for the HomePort button: HTML pages, plain or compressed whatever the browser accepts, streamed,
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

/// <summary>HomePort with the gate on: <c>bar.example.com</c> has the HomePort button, <c>plain.example.com</c> doesn't. Both are open apps.</summary>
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
    private const string Tag = "<script src=\"http://bar.example.com/.homeport/bar.js\" async></script>";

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
        Assert.Equal(Tag, BarInjection.Tag(null, "http://bar.example.com"));
        Assert.Equal("<script src=\"https://app.example.com/.homeport/bar.js\" nonce=\"ab+c/d=\" async></script>", BarInjection.Tag("ab+c/d=", Origin));
        Assert.Equal("<script src=\"https://app.example.com/.homeport/bar.js\" nonce=\"a&quot;&gt;&lt;x\" async></script>", BarInjection.Tag("a\"><x", Origin));
        Assert.Equal("<script src=\"https://a&quot;b/.homeport/bar.js\" async></script>", BarInjection.Tag(null, "https://a\"b"));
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

        Assert.EndsWith("<script src=\"http://bar.example.com/.homeport/bar.js\" nonce=\"r4nd0m\" async></script>", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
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
    public async Task The_script_is_served_only_on_hosts_with_the_button_and_holds_no_user_data()
    {
        var user = await fixture.Factory.AddUserAsync("bar-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        using var signIn = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var session = SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal));

        using var anonymous = await SendAsync("bar.example.com", BarScript.Path, dest: "script");
        using var signedIn = await SendAsync("bar.example.com", BarScript.Path, dest: "script", headers: [("Cookie", session)]);
        using var plain = await SendAsync("plain.example.com", BarScript.Path, dest: "script");
        var script = await anonymous.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.Equal("text/javascript; charset=utf-8", anonymous.Content.Headers.ContentType?.ToString());
        Assert.Equal("nosniff", Header(anonymous, "X-Content-Type-Options"));
        Assert.Contains("{\"portal\":\"https://portal.example.com/\",\"app\":\"bar.example.com\"}", script, StringComparison.Ordinal);
        Assert.Equal(script, await signedIn.Content.ReadAsStringAsync(Cancel));
        Assert.DoesNotContain(user.Username, script, StringComparison.Ordinal);
        Assert.False(signedIn.Headers.Contains("Set-Cookie"));
        Assert.DoesNotContain("fetch(", script, StringComparison.Ordinal);
        Assert.DoesNotContain("XMLHttpRequest", script, StringComparison.Ordinal);
        Assert.DoesNotContain("document.cookie", script, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, plain.StatusCode);
    }

    [Fact]
    public void The_scripts_configuration_is_json_encoded()
    {
        var script = BarScript.Build("https://portal.example.com/", "</script><script>alert(1)</script>'\u2028");

        Assert.DoesNotContain("</script>", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\\u003C/script\\u003E", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__HOMEPORT_BAR_CONFIG__", script, StringComparison.Ordinal);
        Assert.DoesNotContain('\u2028', script);
    }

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

/// <summary>The settings around the HomePort button: the gated app's switch, and tabs that open in the portal's own window.</summary>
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
        Assert.Null(await ChangeAsync(db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form)));
        var id = await QueryAsync(db => db.GatedApps.Where(a => a.Host == "button.example.com").Select(a => a.Id).SingleAsync(Cancel));
        Assert.False(await QueryAsync(db => db.GatedApps.Where(a => a.Id == id).Select(a => a.InjectBar).SingleAsync(Cancel)));

        form.Id = id;
        form.InjectBar = true;
        Assert.Null(await ChangeAsync(db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form)));

        var audit = await QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == "gate.app.update").OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Contains("InjectBar", audit[^1], StringComparison.Ordinal);
        Assert.True(GateConfig.ToRoute(await QueryAsync(db => db.GatedApps.SingleAsync(a => a.Id == id, Cancel)), [], null, [], 1)!.InjectBar);
        Assert.True(GateAdmin.ToForm(await QueryAsync(db => db.GatedApps.SingleAsync(a => a.Id == id, Cancel)), new HashSet<int>(), new HashSet<int>()).InjectBar);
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

        Assert.Contains("href=\"https://same-window.example.test/\" rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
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