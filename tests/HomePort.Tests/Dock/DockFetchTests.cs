using HomePort.Web.Dock;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Dock;

/// <summary>The manifest fetch and the framing check against the fake app (protocol §10.4, §11.4).</summary>
public sealed class DockFetchTests : IAsyncLifetime
{
    private static readonly Uri Host = new("https://homepage.example.test/");
    private static readonly Uri App = new(FakeDockApp.Origin + "/");

    private readonly FakeDockApp _app = new();
    private readonly DockFetch _fetch;

    public DockFetchTests() =>
        _fetch = new DockFetch(new DockFetchSettings(TimeSpan.FromMinutes(5), (_, _) => new KeptHandler(_app.Handler)), NullLogger<DockFetch>.Instance);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_manifest_is_one_anonymous_get_of_the_well_known_address()
    {
        var result = await _fetch.ManifestAsync(App, Host, Ct);

        Assert.Equal("Fake SHIP", result.Value?.Name);
        var request = Assert.Single(_app.Requests);
        Assert.Equal(("GET", "/.well-known/dock-app.json"), (request.Method, request.PathAndQuery));
        Assert.Equal(string.Empty, request.Cookie);
        Assert.Equal(string.Empty, request.Authorization);
    }

    [Theory]
    [InlineData("https://ship.example.test", "https://ship.example.test/.well-known/dock-app.json")]
    [InlineData("https://apps.example.test/ship/", "https://apps.example.test/ship/.well-known/dock-app.json")]
    [InlineData("https://apps.example.test/ship/home", "https://apps.example.test/ship/.well-known/dock-app.json")]
    [InlineData("https://ship.example.test//other.example/", "https://ship.example.test//other.example/.well-known/dock-app.json")]
    public void An_app_under_a_base_path_has_its_manifest_there(string address, string manifest) =>
        Assert.Equal(manifest, DockFetch.ManifestUrl(new Uri(address)).AbsoluteUri);

    [Fact]
    public async Task A_redirect_is_never_followed_for_the_manifest()
    {
        _app.ManifestRedirect = true;

        var result = await _fetch.ManifestAsync(App, Host, Ct);

        Assert.Null(result.Value);
        Assert.Contains("redirect", result.Error, StringComparison.Ordinal);
        Assert.Single(_app.Requests);
    }

    [Fact]
    public async Task Media_types_compare_without_case()
    {
        _app.ManifestContentType = "Application/JSON; charset=UTF-8";

        Assert.NotNull((await _fetch.ManifestAsync(App, Host, Ct)).Value);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("application/json; charset=iso-8859-1")]
    public async Task Only_json_in_utf8_is_read(string contentType)
    {
        _app.ManifestContentType = contentType;

        Assert.Null((await _fetch.ManifestAsync(App, Host, Ct)).Value);
    }

    [Fact]
    public async Task A_manifest_over_64_KiB_is_refused()
    {
        _app.Manifest = FakeDockApp.DefaultManifest.Replace("\"manifestVersion\": 1,", $"\"padding\": \"{new string('x', 70_000)}\", \"manifestVersion\": 1,", StringComparison.Ordinal);

        var result = await _fetch.ManifestAsync(App, Host, Ct);

        Assert.Null(result.Value);
        Assert.Contains("64 KiB", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_http_app_is_never_fetched_for_an_https_HomePort()
    {
        var result = await _fetch.ManifestAsync(new Uri("http://ship.example.test/"), Host, Ct);

        Assert.Null(result.Value);
        Assert.Empty(_app.Requests);
    }

    [Fact]
    public async Task The_framing_check_asks_as_a_frame_and_passes_on_frame_ancestors()
    {
        _app.FrameAncestors.Add("https://homepage.example.test");

        var result = await _fetch.FramingAsync(App, Host, sameSite: true, Ct);

        Assert.False(result.Value?.AnySite);
        var request = Assert.Single(_app.Requests);
        Assert.Equal("iframe", request.FetchDest);
        Assert.Equal("same-site", request.FetchSite);
        Assert.Equal(string.Empty, request.Cookie);
    }

    [Theory]
    [InlineData("https://ship.example.test/", "https://homepage.example.test/", "same-site")]
    [InlineData("https://ship.example.test/", "https://ship.example.test/", "same-origin")]
    [InlineData("https://ship.example.test/", "http://homepage.example.test/", "cross-site")]
    [InlineData("http://ship.example.test/", "http://homepage.example.test/", "")]
    public async Task The_framing_probe_sends_browser_fetch_metadata(string app, string host, string site)
    {
        _app.FrameAncestors.Add(host.TrimEnd('/'));

        await _fetch.FramingAsync(new Uri(app), new Uri(host), sameSite: true, Ct);

        var request = Assert.Single(_app.Requests);
        Assert.Equal(site, request.FetchSite);
        Assert.Equal(site.Length == 0 ? string.Empty : "iframe", request.FetchDest);
    }

    [Fact]
    public async Task An_app_that_hasnt_added_HomePort_fails_the_check()
    {
        _app.FrameAncestors.Add("https://someone-else.example.test");

        Assert.Null((await _fetch.FramingAsync(App, Host, sameSite: true, Ct)).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("script-src 'self'")]
    public async Task No_frame_ancestors_is_no_proof(string csp)
    {
        _app.CspOverride = csp;

        Assert.Null((await _fetch.FramingAsync(App, Host, sameSite: true, Ct)).Value);
    }

    [Fact]
    public async Task A_wildcard_passes_but_is_reported()
    {
        _app.CspOverride = "frame-ancestors https:";

        Assert.True((await _fetch.FramingAsync(App, Host, sameSite: true, Ct)).Value?.AnySite);
    }

    [Fact]
    public async Task Redirects_on_the_apps_own_origin_are_followed()
    {
        _app.FrameAncestors.Add("https://homepage.example.test");
        _app.RootRedirects = 1;

        var result = await _fetch.FramingAsync(App, Host, sameSite: true, Ct);

        Assert.NotNull(result.Value);
        Assert.Equal(["/", "/signin"], _app.Requests.Select(r => r.PathAndQuery));
    }

    [Fact]
    public async Task Only_the_final_answer_after_redirects_is_judged()
    {
        _app.FrameAncestors.Add("https://homepage.example.test");
        _app.RootRedirects = 1;
        _app.RedirectTarget = "/to-own-window";

        var result = await _fetch.FramingAsync(App, Host, sameSite: true, Ct);

        // Neither redirect carries a CSP; the page they end on allows HomePort.
        Assert.NotNull(result.Value);
        Assert.Equal(["/", "/to-own-window", "/in-own-window?page=/signin"], _app.Requests.Select(r => r.PathAndQuery));
        Assert.All(_app.Requests, request => Assert.Equal("iframe", request.FetchDest));
    }

    [Theory]
    [InlineData("https://evil.example.test/")]
    [InlineData("https://ship.example.test:8443/")]
    [InlineData("http://ship.example.test/")]
    [InlineData("/hop/4")]
    public async Task Other_origins_and_long_redirect_chains_fail(string target)
    {
        _app.FrameAncestors.Add("https://homepage.example.test");
        _app.RootRedirects = 1;
        _app.RedirectTarget = target;

        Assert.Null((await _fetch.FramingAsync(App, Host, sameSite: true, Ct)).Value);
        Assert.All(_app.Requests, request => Assert.DoesNotContain("evil", request.PathAndQuery, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_manifest_trickled_out_slowly_still_ends_at_the_time_limit()
    {
        var fetch = new DockFetch(new DockFetchSettings(TimeSpan.FromMilliseconds(300), (_, _) => new StallingBody()), NullLogger<DockFetch>.Instance);

        var result = await fetch.ManifestAsync(App, Host, Ct);

        Assert.Null(result.Value);
        Assert.Contains("in time", result.Error, StringComparison.Ordinal);
    }

    /// <summary>Sends the headers at once, then a body that never finishes until the fetch gives up.</summary>
    private sealed class StallingBody : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(new Stalling()) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return Task.FromResult(response);
        }

        private sealed class Stalling : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }
    }
}