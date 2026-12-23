using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class FrameCheckTests
{
    private static readonly Uri Portal = new("https://portal.example.test");

    /// <summary>HomePort's origin as the test clients see it.</summary>
    internal static readonly Uri LocalPortal = new("http://localhost");

    private static FrameCheckResult Evaluate(string app, params (string Name, string Value)[] headers)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return FrameCheck.Evaluate(response, new Uri(app), Portal);
    }

    [Theory]
    [InlineData("X-Frame-Options", "DENY", FrameVerdict.Blocked)]
    [InlineData("X-Frame-Options", "sameorigin", FrameVerdict.Blocked)]
    [InlineData("X-Frame-Options", "ALLOW-FROM https://portal.example.test", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "default-src 'self'; frame-ancestors 'none'", FrameVerdict.Blocked)]
    [InlineData("Content-Security-Policy", "frame-ancestors 'self'", FrameVerdict.Blocked)]
    [InlineData("Content-Security-Policy", "frame-ancestors https://portal.example.test", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "frame-ancestors *.example.test", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "frame-ancestors https://other.test:8443", FrameVerdict.Blocked)]
    [InlineData("Content-Security-Policy", "frame-ancestors https:", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "frame-ancestors *", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "frame-ancestors https://*", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "frame-ancestors https://*:*", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "frame-ancestors http://*", FrameVerdict.Allowed)]
    [InlineData("Content-Security-Policy", "frame-ancestors https://*:8443", FrameVerdict.Blocked)]
    [InlineData("Content-Security-Policy", "frame-ancestors ftp://*", FrameVerdict.Blocked)]
    [InlineData("Content-Security-Policy", "script-src 'self'", FrameVerdict.Allowed)]
    public void Headers_decide_whether_the_portal_may_frame_the_app(string header, string value, FrameVerdict expected)
    {
        var result = Evaluate("https://app.example.test/", (header, value));

        Assert.Equal(expected, result.Verdict);
        Assert.Equal(expected == FrameVerdict.Blocked, result.SuggestNewWindow);
    }

    [Fact]
    public void Frame_ancestors_wins_over_x_frame_options() =>
        Assert.Equal(FrameVerdict.Allowed,
            Evaluate("https://app.example.test/", ("X-Frame-Options", "DENY"), ("Content-Security-Policy", "frame-ancestors https://portal.example.test")).Verdict);

    [Fact]
    public void An_app_without_framing_headers_is_allowed() => Assert.Equal(FrameVerdict.Allowed, Evaluate("https://app.example.test/").Verdict);

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.8.9.10", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("fd20:ce::254", false)]
    [InlineData("100.100.100.200", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("203.0.113.7", true)]
    [InlineData("2001:db8::1", true)]
    public void Loopback_link_local_and_metadata_addresses_are_never_contacted(string address, bool allowed) =>
        Assert.Equal(allowed, FrameCheck.IsAllowedAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("ftp://app.example.test/")]
    [InlineData("https://user:secret@app.example.test/")]
    [InlineData("/relative")]
    [InlineData("javascript:alert(1)")]
    public void Only_plain_http_addresses_are_checked(string url) => Assert.False(FrameCheck.IsCheckableUrl(url, out _));

    [Fact]
    public void A_hint_stops_applying_once_the_address_changes()
    {
        var tab = new Tab { Id = 7, Name = "app", Url = "https://app.example.test" };
        var hints = new TabFrameHints { Blocked = { [7] = TabFrameHints.Hash(Portal, "https://app.example.test") } };

        Assert.True(hints.IsBlocked(tab, Portal));
        tab.Url = "https://elsewhere.example.test";
        Assert.False(hints.IsBlocked(tab, Portal));
    }

    [Fact]
    public void A_hint_only_applies_on_the_portal_origin_it_was_checked_for()
    {
        var tab = new Tab { Id = 7, Name = "app", Url = "http://app.example.test" };
        var hints = new TabFrameHints { Blocked = { [7] = TabFrameHints.Hash(new Uri("https://Portal.example.test:443/"), tab.Url) } };

        Assert.True(hints.IsBlocked(tab, Portal));
        Assert.False(hints.IsBlocked(tab, new Uri("http://portal.example.test")));
        Assert.False(hints.IsBlocked(tab, new Uri("https://portal.example.test:8443")));
    }

    [Theory]
    [InlineData("http://portal.example.test:80", true)]
    [InlineData("http://portal.example.test", true)]
    [InlineData("portal.example.test:80", true)]
    [InlineData("https://portal.example.test:80", false)]
    [InlineData("http://portal.example.test:8080", false)]
    public void An_http_source_on_port_80_matches_the_https_portal_on_443(string source, bool allowed) =>
        Assert.Equal(allowed ? FrameVerdict.Allowed : FrameVerdict.Blocked,
            Evaluate("http://app.example.test/", ("Content-Security-Policy", $"frame-ancestors {source}")).Verdict);
}

/// <summary>The frame-check endpoint with HomePort's real client: the guards hold before anything is sent.</summary>
public sealed class FrameCheckEndpointTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public FrameCheckEndpointTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Uri Path = new(TabsEndpoints.FrameCheckPath, UriKind.Relative);

    [Fact]
    public async Task Only_co_admins_may_ask()
    {
        using var guest = _factory.AnonymousClient();
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("frame-user", GroupLevels.User));

        using var anonymous = await guest.PostAsJsonAsync(Path, new { url = "https://app.example.test" }, Ct);
        using var denied = await user.PostAsJsonAsync(Path, new { url = "https://app.example.test" }, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task A_form_post_from_another_page_is_refused()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("frame-form", GroupLevels.CoAdmin));

        using var response = await client.PostAsync(Path, new FormUrlEncodedContent([new("url", "https://app.example.test")]), Ct);

        Assert.True(response.StatusCode is HttpStatusCode.UnsupportedMediaType or HttpStatusCode.BadRequest, response.StatusCode.ToString());
    }

    [Theory]
    [InlineData("http://127.0.0.1:{0}/")]
    [InlineData("http://localhost:{0}/")]
    [InlineData("http://[::1]:{0}/")]
    public async Task Loopback_apps_are_not_contacted(string template)
    {
        using var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = true;
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"frame-loop-{template.Length}-{port}", GroupLevels.CoAdmin));

        var result = await CheckAsync(client, string.Format(System.Globalization.CultureInfo.InvariantCulture, template, port));

        Assert.Equal("unknown", result.GetProperty("verdict").GetString());
        Assert.Equal(FrameCheck.CouldNotTell.Message, result.GetProperty("message").GetString());
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task The_cloud_metadata_address_is_not_contacted()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("frame-metadata", GroupLevels.CoAdmin));

        var result = await CheckAsync(client, "http://169.254.169.254/latest/meta-data/");

        Assert.Equal("unknown", result.GetProperty("verdict").GetString());
        Assert.Equal(FrameCheck.CouldNotTell.Message, result.GetProperty("message").GetString());
    }

    internal static async Task<JsonElement> CheckAsync(HttpClient client, string url, int? tabId = null)
    {
        using var response = await client.PostAsJsonAsync(Path, new { url, tabId }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).Clone();
    }
}

/// <summary>The frame-check endpoint against a stand-in app: redirects, cookies, the timeout and the stored hint.</summary>
public sealed class FrameCheckFakeAppTests : IClassFixture<FrameCheckFakeAppTests.Factory>
{
    private readonly Factory _factory;

    public FrameCheckFakeAppTests(Factory factory)
    {
        _factory = factory;
        factory.App.Requests.Clear();
        factory.App.Respond = null;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Factory : IDisposable
    {
        public FakeFrameApp App { get; } = new();

        public HomePortFactory Host { get; }

        public Factory() => Host = new HomePortFactory
        {
            // The stand-in app answers every check (disposing it after each one does nothing).
            TestServices = services => services.AddSingleton(new FrameCheckSettings(TimeSpan.FromMilliseconds(500), _ => App)),
        };

        public void Dispose() => Host.Dispose();
    }

    public sealed class FakeFrameApp : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Respond { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            return Respond?.Invoke(request, cancellationToken) ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private async Task<HttpClient> CoAdminAsync() =>
        await _factory.Host.SignedInClientAsync(await _factory.Host.AddUserAsync("fake-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.CoAdmin));

    [Theory]
    [InlineData("https://portal.example.test/app/", "https://portal.example.test/", "same-origin")]
    [InlineData("https://ship.example.test/", "https://portal.example.test/", "same-site")]
    [InlineData("https://ship.example.test/", "https://portal.other.test/", "cross-site")]
    [InlineData("https://ship.example.test/", "http://portal.example.test/", "cross-site")]
    [InlineData("http://ship.example.test/", "http://portal.example.test/", "")]
    public async Task The_probe_sends_the_browsers_fetch_metadata(string app, string portal, string site)
    {
        var check = new FrameCheck(new FrameCheckSettings(TimeSpan.FromSeconds(5), _ => _factory.App), Microsoft.Extensions.Logging.Abstractions.NullLogger<FrameCheck>.Instance);

        await check.CheckAsync(app, new Uri(portal), Ct);

        var request = Assert.Single(_factory.App.Requests);
        Assert.Equal(site, request.Headers.TryGetValues("Sec-Fetch-Site", out var values) ? values.Single() : string.Empty);
        Assert.Equal(site.Length == 0, !request.Headers.Contains("Sec-Fetch-Dest"));
    }

    [Fact]
    public async Task Redirects_keep_the_least_trusted_fetch_site()
    {
        _factory.App.Respond = (request, _) =>
        {
            if (request.RequestUri!.Port == 8443)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://portal.example.test/final");
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };
        var check = new FrameCheck(new FrameCheckSettings(TimeSpan.FromSeconds(5), _ => _factory.App), Microsoft.Extensions.Logging.Abstractions.NullLogger<FrameCheck>.Instance);

        await check.CheckAsync("https://portal.example.test:8443/", new Uri("https://portal.example.test"), Ct);

        Assert.Equal(["same-site", "same-site"], _factory.App.Requests.Select(r => r.Headers.GetValues("Sec-Fetch-Site").Single()));
    }

    [Fact]
    public async Task Redirects_to_another_host_are_not_followed()
    {
        _factory.App.Respond = (request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://elsewhere.example.test/login");
            return Task.FromResult(response);
        };
        using var client = await CoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, "https://app.example.test/");

        Assert.Equal("unknown", result.GetProperty("verdict").GetString());
        Assert.Equal(FrameCheck.CouldNotTell.Message, result.GetProperty("message").GetString());
        Assert.DoesNotContain("elsewhere", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.All(_factory.App.Requests, r => Assert.Equal("app.example.test", r.RequestUri!.Host));
    }

    [Fact]
    public async Task Redirects_on_the_same_host_are_followed_and_judged_by_the_last_answer()
    {
        _factory.App.Respond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/web/", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            var page = new HttpResponseMessage(HttpStatusCode.OK);
            page.Headers.TryAddWithoutValidation("X-Frame-Options", "DENY");
            return Task.FromResult(page);
        };
        using var client = await CoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, "https://app.example.test/");

        Assert.Equal("blocked", result.GetProperty("verdict").GetString());
        Assert.True(result.GetProperty("suggestNewWindow").GetBoolean());
        Assert.Equal<string>(["/", "/web/"], _factory.App.Requests.Select(r => r.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task No_cookies_or_credentials_go_to_the_app()
    {
        using var client = await CoAdminAsync();

        await FrameCheckEndpointTests.CheckAsync(client, "https://app.example.test/");

        var request = Assert.Single(_factory.App.Requests);
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.Null(request.Headers.Authorization);
        Assert.Equal(HttpMethod.Get, request.Method);
        // Asked as a frame, as a browser would: some apps refuse only windows.
        Assert.Equal("iframe", request.Headers.GetValues("Sec-Fetch-Dest").Single());
    }

    [Fact]
    public async Task An_app_that_never_answers_times_out()
    {
        _factory.App.Respond = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        using var client = await CoAdminAsync();

        var started = DateTime.UtcNow;
        var result = await FrameCheckEndpointTests.CheckAsync(client, "https://slow.example.test/");

        Assert.Equal("unknown", result.GetProperty("verdict").GetString());
        Assert.Equal(FrameCheck.CouldNotTell.Message, result.GetProperty("message").GetString());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Https_portal_never_frames_an_http_app_and_nothing_is_fetched()
    {
        var factory = _factory.Host;
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using var signin = await client.GetAsync(new Uri($"/test/signin?user={(await factory.AddUserAsync("https-admin", GroupLevels.CoAdmin)).Id}", UriKind.Relative), Ct);

        var result = await FrameCheckEndpointTests.CheckAsync(client, "http://app.example.test/");

        Assert.Equal("blocked", result.GetProperty("verdict").GetString());
        Assert.Empty(_factory.App.Requests);
    }

    [Theory]
    [InlineData("http://localhost:8123/")]
    [InlineData("http://ha.localhost/")]
    public async Task An_http_app_on_this_computer_is_not_mixed_content_under_an_https_portal(string url)
    {
        using var client = await HttpsCoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, url);

        // Browsers allow it there. (This class's stand-in app answers for every host; for real, HomePort doesn't contact
        // this computer's addresses, see Loopback_apps_are_not_contacted.)
        Assert.NotEqual(FrameCheck.MixedContent.Message, result.GetProperty("message").GetString());
        Assert.NotEqual("blocked", result.GetProperty("verdict").GetString());
    }

    [Fact]
    public async Task A_blocked_saved_tab_is_remembered_for_the_portal_until_it_checks_out()
    {
        var tab = new Tab { Name = "Hinted", Url = "https://hinted.example.test/", Image = "dashboard-icons::plex", Enabled = true };
        await _factory.Host.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        using var client = await CoAdminAsync();
        var block = true;
        _factory.App.Respond = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (block)
            {
                response.Headers.TryAddWithoutValidation("Content-Security-Policy", "frame-ancestors 'none'");
            }

            return Task.FromResult(response);
        };

        await FrameCheckEndpointTests.CheckAsync(client, tab.Url, tab.Id);
        var blocked = await HintAsync(tab);
        block = false;
        await FrameCheckEndpointTests.CheckAsync(client, tab.Url, tab.Id);
        var cleared = await HintAsync(tab);

        Assert.True(blocked);
        Assert.False(cleared);
    }

    private async Task<bool> HintAsync(Tab tab, Uri? portal = null)
    {
        await using var scope = _factory.Host.Services.CreateAsyncScope();
        return (await TabFrameHints.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct)).IsBlocked(tab, portal ?? FrameCheckTests.LocalPortal);
    }

    private async Task<bool> AnyHintAsync(Tab tab)
    {
        await using var scope = _factory.Host.Services.CreateAsyncScope();
        return (await TabFrameHints.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct)).Blocked.ContainsKey(tab.Id);
    }

    [Fact]
    public async Task An_address_with_variables_saves_no_hint_even_when_blocked_for_the_admin()
    {
        var tab = new Tab { Name = "PerUser", Url = "https://peruser.example.test/{username}", Image = "dashboard-icons::plex", Enabled = true };
        await _factory.Host.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        _factory.App.Respond = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("X-Frame-Options", "DENY");
            return Task.FromResult(response);
        };
        using var client = await CoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, tab.Url, tab.Id);

        Assert.Equal("blocked", result.GetProperty("verdict").GetString());
        Assert.False(await AnyHintAsync(tab));
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> RedirectTo(string location) => (request, _) =>
    {
        if (request.RequestUri!.AbsolutePath != "/")
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }

        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return Task.FromResult(response);
    };

    private async Task<HttpClient> HttpsCoAdminAsync()
    {
        var client = _factory.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var user = await _factory.Host.AddUserAsync("https-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.CoAdmin);
        using var signin = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        return client;
    }

    [Fact]
    public async Task A_same_host_redirect_from_https_to_http_is_mixed_content_and_keeps_the_hint()
    {
        var tab = new Tab { Name = "Downgrades", Url = "https://downgrade.example.test/", Image = "dashboard-icons::plex", Enabled = true };
        await _factory.Host.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        _factory.App.Respond = RedirectTo("http://downgrade.example.test/web/");
        using var client = await HttpsCoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, tab.Url, tab.Id);

        Assert.Equal("blocked", result.GetProperty("verdict").GetString());
        Assert.Equal(FrameCheck.MixedContent.Message, result.GetProperty("message").GetString());
        Assert.Single(_factory.App.Requests);
        Assert.True(await HintAsync(tab, new Uri("https://localhost")));
        Assert.False(await HintAsync(tab, new Uri("http://localhost")));
    }

    [Fact]
    public async Task A_redirect_to_another_scheme_is_not_followed()
    {
        _factory.App.Respond = RedirectTo("https://upgrade.example.test/web/");
        using var client = await CoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, "http://upgrade.example.test/");

        Assert.Equal("unknown", result.GetProperty("verdict").GetString());
        Assert.Single(_factory.App.Requests);
    }

    [Fact]
    public async Task A_refused_connection_reads_like_every_other_failure()
    {
        _factory.App.Respond = (_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "synthetic refusal");
        using var client = await CoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, "https://refused.example.test:8443/");

        Assert.Equal("unknown", result.GetProperty("verdict").GetString());
        Assert.Equal(FrameCheck.CouldNotTell.Message, result.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_tls_failure_without_a_certificate_check_reads_like_no_answer()
    {
        _factory.App.Respond = (_, _) => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "synthetic TLS failure",
            new System.Security.Authentication.AuthenticationException("synthetic"));
        using var client = await CoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, "https://tls.example.test/");

        Assert.Equal(FrameCheck.CouldNotTell.Message, result.GetProperty("message").GetString());
    }
    [Fact]
    public async Task The_editor_drops_an_answer_for_an_address_that_changed_meanwhile()
    {
        var user = await _factory.Host.AddUserAsync("editor-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.CoAdmin);
        var caller = new HomePort.Web.Auth.CurrentUser(user.Id, user.Username, user.GroupId, null);
        var address = "https://first.example.test/";
        _factory.App.Respond = (_, _) =>
        {
            address = "https://second.example.test/";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };
        await using var scope = _factory.Host.Services.CreateAsyncScope();

        var stale = await FrameCheckGate.CheckEditorAddressAsync(scope.ServiceProvider, caller, "https://first.example.test/", new Uri("https://portal.example.test"), () => address, Ct);
        var current = await FrameCheckGate.CheckEditorAddressAsync(scope.ServiceProvider, caller, address, new Uri("https://portal.example.test"), () => address, Ct);

        Assert.Null(stale);
        Assert.Equal(FrameVerdict.Allowed, current?.Verdict);
    }

    [Fact]
    public async Task Variables_are_filled_in_for_the_calling_admin()
    {
        var user = await _factory.Host.AddUserAsync("vars-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.CoAdmin);
        await _factory.Host.UpdateAsync(async db =>
        {
            (await db.Users.FindAsync([user.Id], Ct))!.Email = "vars@example.test";
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.Host.SignedInClientAsync(user);

        await FrameCheckEndpointTests.CheckAsync(client, "https://vars.example.test/{username}/{email}/{group}");

        var request = Assert.Single(_factory.App.Requests);
        Assert.Equal($"/{user.Username}/vars@example.test/Co-Admin", Uri.UnescapeDataString(request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task A_variable_without_a_value_is_not_checked_and_saves_no_hint()
    {
        var tab = new Tab { Name = "Komga", Url = "https://komga.example.test/?token={komga}", Image = "dashboard-icons::komga", Enabled = true };
        await _factory.Host.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        _factory.App.Respond = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("X-Frame-Options", "DENY");
            return Task.FromResult(response);
        };
        using var client = await CoAdminAsync();

        var result = await FrameCheckEndpointTests.CheckAsync(client, tab.Url, tab.Id);

        Assert.Equal(FrameCheckGate.Unfillable.Message, result.GetProperty("message").GetString());
        Assert.Empty(_factory.App.Requests);
        Assert.False(await HintAsync(tab));
    }

    [Fact]
    public async Task Each_person_gets_a_few_checks_a_minute()
    {
        using var client = await CoAdminAsync();
        for (var i = 0; i < FrameCheckGate.ChecksPerMinute; i++)
        {
            await FrameCheckEndpointTests.CheckAsync(client, $"https://limit.example.test/{i}");
        }

        using var limited = await client.PostAsJsonAsync(new Uri(TabsEndpoints.FrameCheckPath, UriKind.Relative), new { url = "https://limit.example.test/again" }, Ct);
        using var other = await CoAdminAsync();
        await FrameCheckEndpointTests.CheckAsync(other, "https://limit.example.test/other");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(FrameCheckGate.ChecksPerMinute + 1, _factory.App.Requests.Count);
    }

    [Fact]
    public async Task Saved_and_imported_tabs_are_checked_without_anyone_pressing_check()
    {
        var refusing = new Tab { Name = "Sweep Refuses", Url = "https://sweep-refuses.example.test/", Type = TabType.Iframe, Enabled = true };
        var fine = new Tab { Name = "Sweep Fine", Url = "https://sweep-fine.example.test/", Type = TabType.Iframe, Enabled = true };
        var personal = new Tab { Name = "Sweep Personal", Url = "https://sweep-refuses.example.test/{username}/", Type = TabType.Iframe, Enabled = true };
        var local = new Tab { Name = "Sweep Local", Url = "http://localhost:8123/", Type = TabType.Iframe, Enabled = true };
        await _factory.Host.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(refusing, fine, personal, local);
            await db.SaveChangesAsync(Ct);
        });
        _factory.App.Respond = (request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.RequestUri!.Host == "sweep-refuses.example.test")
            {
                response.Headers.TryAddWithoutValidation("X-Frame-Options", "DENY");
            }

            return Task.FromResult(response);
        };
        var admin = await _factory.Host.AddUserAsync("sweep-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);

        await TabFrameSweep.RunAsync(_factory.Host.Services.GetRequiredService<IServiceScopeFactory>(), new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null),
            new Uri("https://homeport.example.test"), [refusing.Id, fine.Id, personal.Id, local.Id], "a test", Ct);

        Assert.True(await HintAsync(refusing, new Uri("https://homeport.example.test")));
        Assert.False(await AnyHintAsync(fine));
        // An app on this computer would read as http:// under https:// (mixed content), which browsers allow for it.
        Assert.False(await AnyHintAsync(local));
        // Neither it nor an address with variables (somewhere else for each person) is contacted.
        Assert.Equal(2, _factory.App.Requests.Count);
        await using var scope = _factory.Host.Services.CreateAsyncScope();
        var entry = Assert.Single(scope.ServiceProvider.GetRequiredService<HomePortDb>().AuditLog.Where(e => e.Action == "tab.framecheck" && e.UserId == admin.Id));
        Assert.Equal("Frame check after a test: 2 tab(s), 1 can't be shown inside HomePort", entry.Detail);
    }

    [Fact]
    public async Task Every_check_is_audited_with_host_port_and_verdict_only()
    {
        var user = await _factory.Host.AddUserAsync("audited-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.CoAdmin);
        using var client = await _factory.Host.SignedInClientAsync(user);

        await FrameCheckEndpointTests.CheckAsync(client, "https://audited.example.test:8443/secret-path?token=abc");

        await using var scope = _factory.Host.Services.CreateAsyncScope();
        var entry = Assert.Single(scope.ServiceProvider.GetRequiredService<HomePortDb>().AuditLog.Where(e => e.Action == "tab.framecheck" && e.UserId == user.Id));
        Assert.Equal("Frame check of audited.example.test:8443: allowed", entry.Detail);
    }
}

/// <summary>
/// The real handler against listeners on this machine (loopback allowed for the test): a self-signed TLS server is
/// reported as an untrusted certificate, while a port that doesn't speak TLS reads like any other non-answer.
/// </summary>
public sealed class FrameCheckTlsTests : IClassFixture<FrameCheckTlsTests.Factory>
{
    private readonly HomePortFactory _factory;

    public FrameCheckTlsTests(Factory factory) => _factory = factory.Host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Factory : IDisposable
    {
        public HomePortFactory Host { get; } = new()
        {
            TestServices = services => services.AddSingleton(
                new FrameCheckSettings(FrameCheck.Timeout, certificateRefused => FrameCheck.CreateHandler(_ => true, certificateRefused))),
        };

        public void Dispose() => Host.Dispose();
    }

    private static async Task ServeOnceAsync(TcpListener listener, Func<NetworkStream, Task> serve)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync(Ct);
            await serve(client.GetStream());
        }
        catch (Exception exception) when (exception is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException or SocketException)
        {
            // The check hangs up once it has seen enough.
        }
    }

    private async Task<(JsonElement Result, Tab Tab)> CheckAsync(int port, string name)
    {
        var tab = new Tab { Name = name, Url = $"https://127.0.0.1:{port}/", Image = "dashboard-icons::plex", Enabled = true };
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync(name, GroupLevels.CoAdmin));
        return (await FrameCheckEndpointTests.CheckAsync(client, tab.Url, tab.Id), tab);
    }

    [Fact]
    public async Task A_port_that_answers_without_tls_reads_like_no_answer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeOnceAsync(listener, async stream =>
        {
            await stream.WriteAsync("SSH-2.0-OpenSSH_9.6\r\n"u8.ToArray(), Ct);
            // Wait until the check gives up and hangs up.
            while (await stream.ReadAsync(new byte[4096], Ct) > 0)
            {
            }
        });

        var (result, _) = await CheckAsync(((IPEndPoint)listener.LocalEndpoint).Port, "tls-ssh");
        await server;

        Assert.Equal(FrameCheck.CouldNotTell.Message, result.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_self_signed_certificate_is_refused_and_saves_no_hint()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
            [new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1")], false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            created.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeOnceAsync(listener, async stream =>
        {
            await using var tls = new System.Net.Security.SslStream(stream);
            await tls.AuthenticateAsServerAsync(certificate);
        });

        var (result, tab) = await CheckAsync(((IPEndPoint)listener.LocalEndpoint).Port, "tls-selfsigned");
        await server;

        Assert.Equal(FrameCheck.UntrustedCertificate.Message, result.GetProperty("message").GetString());
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.False((await TabFrameHints.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct)).IsBlocked(tab, FrameCheckTests.LocalPortal));
    }
}

public sealed class FrameCheckGateTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void The_limit_is_per_person_and_frees_up_after_a_minute()
    {
        var time = new ManualTime();
        var gate = new FrameCheckGate(time);

        Assert.All(Enumerable.Range(0, FrameCheckGate.ChecksPerMinute), _ => Assert.True(gate.TryStart(1)));
        Assert.False(gate.TryStart(1));
        Assert.True(gate.TryStart(2));
        time.Now += TimeSpan.FromSeconds(61);
        Assert.True(gate.TryStart(1));
    }
}

/// <summary>Hints go when their tab goes, however it was deleted.</summary>
public sealed class TabFrameHintCleanupTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public TabFrameHintCleanupTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Tab> AddBlockedTabAsync(string name)
    {
        var tab = new Tab { Name = name, Url = $"https://{name}.example.test/", Image = "dashboard-icons::plex", Enabled = true };
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            await TabFrameHints.RecordAsync(db, new SettingsStore(db, TimeProvider.System), tab.Id, tab.Url, FrameCheckTests.LocalPortal, FrameVerdict.Blocked, Ct);
        });
        return tab;
    }

    private async Task<TabFrameHints> HintsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await TabFrameHints.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct);
    }

    [Fact]
    public async Task Concurrent_records_all_land()
    {
        var tabs = new List<Tab>();
        await _factory.UpdateAsync(async db =>
        {
            for (var i = 0; i < 16; i++)
            {
                var tab = new Tab { Name = $"concurrent{i}", Url = $"https://c{i}.example.test/", Image = "dashboard-icons::plex", Enabled = true };
                db.Tabs.Add(tab);
                tabs.Add(tab);
            }

            await db.SaveChangesAsync(Ct);
        });

        await Task.WhenAll(tabs.Select(tab => Task.Run(async () =>
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await TabFrameHints.RecordAsync(db, scope.ServiceProvider.GetRequiredService<SettingsStore>(), tab.Id, tab.Url, FrameCheckTests.LocalPortal, FrameVerdict.Blocked, Ct);
        }, Ct)));

        var hints = await HintsAsync();
        Assert.All(tabs, tab => Assert.True(hints.IsBlocked(tab, FrameCheckTests.LocalPortal)));
    }

    [Fact]
    public async Task A_delete_holding_the_write_lock_and_a_record_both_finish()
    {
        var deleted = await AddBlockedTabAsync("deletedwhile");
        var recorded = new Tab { Name = "recordedwhile", Url = "https://recordedwhile.example.test/", Image = "dashboard-icons::plex", Enabled = true };
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(recorded);
            await db.SaveChangesAsync(Ct);
        });
        var holding = new TaskCompletionSource();

        var deleting = Task.Run(async () =>
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await HomePort.Web.Admin.AdminWrite.RunAsync(db, async () =>
            {
                db.Tabs.Remove((await db.Tabs.FindAsync([deleted.Id], Ct))!);
                await db.SaveChangesAsync(Ct);
                holding.SetResult();
                await Task.Delay(300, Ct);
                await TabFrameHints.ForgetAsync(db, scope.ServiceProvider.GetRequiredService<SettingsStore>(), deleted.Id, Ct);
                return null;
            }, Ct);
        }, Ct);
        await holding.Task;
        var recording = Task.Run(async () =>
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            await TabFrameHints.RecordAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider.GetRequiredService<SettingsStore>(),
                recorded.Id, recorded.Url, FrameCheckTests.LocalPortal, FrameVerdict.Blocked, Ct);
        }, Ct);

        await Task.WhenAll(deleting, recording).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var hints = await HintsAsync();
        Assert.DoesNotContain(deleted.Id, hints.Blocked.Keys);
        Assert.True(hints.IsBlocked(recorded, FrameCheckTests.LocalPortal));
    }

    [Fact]
    public async Task Deleting_a_tab_through_the_compat_api_forgets_its_hint()
    {
        var tab = await AddBlockedTabAsync("compatdeleted");
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("hint-co", GroupLevels.CoAdmin));

        using var response = await client.DeleteAsync(new Uri($"/api/v2/tabs/{tab.Id}", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.DoesNotContain(tab.Id, (await HintsAsync()).Blocked.Keys);
    }

    [Fact]
    public async Task A_verdict_only_applies_while_the_tab_still_has_the_checked_address()
    {
        var tab = await AddBlockedTabAsync("movedaway");
        await _factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            // A check of an address the tab no longer has, blocked or allowed, changes nothing.
            await TabFrameHints.RecordAsync(db, settings, tab.Id, "https://old.example.test/", FrameCheckTests.LocalPortal, FrameVerdict.Allowed, Ct);
            var other = new Tab { Name = "changedmeanwhile", Url = "https://new.example.test/", Image = "dashboard-icons::plex", Enabled = true };
            db.Tabs.Add(other);
            await db.SaveChangesAsync(Ct);
            await TabFrameHints.RecordAsync(db, settings, other.Id, "https://old.example.test/", FrameCheckTests.LocalPortal, FrameVerdict.Blocked, Ct);
            Assert.DoesNotContain(other.Id, (await TabFrameHints.LoadAsync(settings, Ct)).Blocked.Keys);
        });

        Assert.True((await HintsAsync()).IsBlocked(tab, FrameCheckTests.LocalPortal));
    }

    [Fact]
    public async Task Saving_hints_drops_tabs_that_no_longer_exist()
    {
        var gone = await AddBlockedTabAsync("silentlygone");
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Remove(await db.Tabs.FindAsync([gone.Id], Ct) ?? throw new InvalidOperationException());
            await db.SaveChangesAsync(Ct);
        });

        var kept = await AddBlockedTabAsync("stillhere");

        var hints = await HintsAsync();
        Assert.DoesNotContain(gone.Id, hints.Blocked.Keys);
        Assert.True(hints.IsBlocked(kept, FrameCheckTests.LocalPortal));
    }
}
