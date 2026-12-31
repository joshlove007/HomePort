using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace HomePort.Tests.Gate;

/// <summary>Names such as <c>bücher.example.com</c>, which browsers send as <c>xn--bcher-kva</c> and .NET hands over readable.</summary>
public sealed class InternationalHostTests : IAsyncLifetime
{
    private const string Portal = "xn--hmepage-90a.example.com";
    private const string App = "xn--bcher-kva.example.com";
    private const string Closed = "xn--gschlossen-x7a.example.com";

    private const string Broken = "xn--a.example.com";
    private const string Other = "xn--mnchen-3ya.example.com";

    private readonly RefuseAll _refuse = new();
    private readonly HomePortFactory _factory;

    private GateBackend _backend = null!;
    private Uri _http = null!;

    public InternationalHostTests() => _factory = new()
    {
        Settings = [("HomePort:PublicUrl", "https://" + Portal), ("HomePort:TrustedProxyNetworks:0", "10.250.80.1/32")],
        ConfigureServices = services => services.AddSingleton<IProxyConfigFilter>(_refuse),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _backend = await GateBackend.StartAsync();
        _factory.UseKestrel(0);
        _factory.StartServer();
        _http = _factory.ClientOptions.BaseAddress;
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true, LanNetworks = [] }, Ct);
            GatedApp Made(string host, GateMode mode) => new() { Host = host, BackendUrl = _backend.Url, AllowLocalBackend = true, Mode = mode, MinGroupId = GroupLevels.User };
            // The first one isn't the right way to write any name. It must not take the others down.
            db.GatedApps.AddRange(Made(Broken, GateMode.Open), Made(App, GateMode.Open), Made(Closed, GateMode.Gate), Made("plain.example.com", GateMode.Open));
            await db.SaveChangesAsync(Ct);
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _backend.DisposeAsync();
    }

    [Fact]
    public async Task The_gate_and_the_portal_know_their_names()
    {
        foreach (var app in new[] { App, App.ToUpperInvariant(), App + ".", App + ":8443", "plain.example.com" })
        {
            using var answer = await SendAsync(app, "/some/page");
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Contains("/some/page", await answer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using var portal = await SendAsync(Portal, "/signin");
        Assert.Equal(HttpStatusCode.OK, portal.StatusCode);
    }

    [Fact]
    public async Task An_app_the_proxy_cant_use_is_closed_and_says_so()
    {
        var gate = _factory.Services.GetRequiredService<GateConfig>();
        var health = _factory.Services.GetRequiredService<GateHealth>();
        var ids = await _factory.QueryAsync(db => db.GatedApps.ToDictionaryAsync(app => app.Host, app => app.Id, Ct));
        Assert.Contains("isn't a valid name", gate.Refusal(ids[Broken]), StringComparison.Ordinal);
        Assert.False(health.Status(ids[Broken])!.Up);
        Assert.Null(gate.Refusal(ids[App]));
        // It stays the gate's name: closed, and not one of HomePort's own.
        Assert.NotNull(gate.Match(new HostString(Broken)));
        Assert.Null(gate.EndpointFor(gate.Find(ids[Broken])!));
        Assert.Contains(_factory.Logs.Entries, entry => entry.Message.StartsWith($"Gated app {ids[Broken]} is closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_was_open_before_isnt_served_when_the_proxy_refuses_everything_new()
    {
        using (var before = await SendAsync(App, "/some/page"))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        // The app is for signed-in people from now on, but the proxy doesn't take the new configuration.
        _refuse.On = true;
        await _factory.UpdateAsync(db => db.GatedApps.Where(app => app.Host == App).ExecuteUpdateAsync(set => set.SetProperty(app => app.Mode, GateMode.Gate), Ct));
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var after = await SendAsync(App, "/some/page");
        Assert.NotEqual(HttpStatusCode.OK, after.StatusCode);
        using var other = await SendAsync("plain.example.com", "/some/page");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, other.StatusCode);
    }

    [Fact]
    public async Task The_admin_pages_say_when_the_proxy_refuses_everything_until_it_loads_again()
    {
        const string Sentence = "HomePort couldn&#x27;t load the gate&#x27;s settings, so nobody gets in.";
        var gate = _factory.Services.GetRequiredService<GateConfig>();
        var health = _factory.Services.GetRequiredService<GateHealth>();
        var ids = await _factory.QueryAsync(db => db.GatedApps.ToDictionaryAsync(app => app.Host, app => app.Id, Ct));
        var admin = await _factory.AddUserAsync("gate-admin", GroupLevels.Admin);
        using var signedIn = await SendAsync(Portal, $"/test/signin?user={admin.Id}");
        var session = Cookies(signedIn);

        async Task<string> PageAsync(string path)
        {
            using var page = await SendAsync(Portal, path, cookies: session);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            return await page.Content.ReadAsStringAsync(Ct);
        }

        async Task<bool> ServedAsync(string host)
        {
            var json = System.Text.Json.JsonElement.Parse(await PageAsync("/api/admin/v1/gate/health"));
            return json.GetProperty("items").EnumerateArray().Single(app => app.GetProperty("id").GetInt32() == ids[host]).GetProperty("health").GetProperty("served").GetBoolean();
        }

        Assert.Null(gate.LoadProblem);
        Assert.True(await ServedAsync(App));

        _refuse.On = true;
        await gate.ReloadAsync(Ct);
        Assert.StartsWith("HomePort couldn't load the gate's settings", gate.Refusal(ids[App]), StringComparison.Ordinal);
        // The app that is refused by itself keeps its own reason.
        Assert.Contains("isn't a valid name", gate.Refusal(ids[Broken]), StringComparison.Ordinal);
        Assert.Null(gate.Refusal(int.MaxValue));
        Assert.False(health.Status(ids[App])!.Up);
        Assert.False(await ServedAsync(App));
        Assert.Contains(Sentence, await PageAsync("/admin/gate"), StringComparison.Ordinal);
        Assert.Contains("Couldn&#x27;t load its settings, so nobody gets in", await PageAsync("/admin"), StringComparison.Ordinal);

        // As saving an app or the gate does.
        _refuse.On = false;
        await gate.ReloadAsync(Ct);
        Assert.Null(gate.Refusal(ids[App]));
        Assert.True(await ServedAsync(App));
        Assert.DoesNotContain(Sentence, await PageAsync("/admin/gate"), StringComparison.Ordinal);
        Assert.DoesNotContain("load its settings", await PageAsync("/admin"), StringComparison.Ordinal);
        using var answer = await SendAsync(App, "/some/page");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
    }

    [Fact]
    public async Task Turning_the_gate_off_ends_the_problem()
    {
        var gate = _factory.Services.GetRequiredService<GateConfig>();
        _refuse.On = true;
        await gate.ReloadAsync(Ct);
        Assert.NotNull(gate.LoadProblem);

        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = false, LanNetworks = [] }, Ct));
        await gate.ReloadAsync(Ct);
        Assert.Null(gate.LoadProblem);
    }

    [Fact]
    public async Task Invalid_host_names_share_one_short_log_line()
    {
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(Broken, "/signin"));
        }

        var line = Assert.Single(_factory.Logs.Entries, entry => entry.Category == HostNameLogs.Category && entry.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Equal("Refused 1 request(s) with an invalid host name (logged once every 10 minutes at most)", line.Message);
    }

    [Theory]
    [InlineData("Bücher.example.com", App)]
    [InlineData(App, App)]
    [InlineData(Broken, null)]
    [InlineData("ｅxample.com", null)]
    [InlineData("plain.example.com", "plain.example.com")]
    public void An_apps_address_is_kept_in_ascii(string typed, string? kept) => Assert.Equal(kept, GateRules.NormalizeAppHost(typed));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_app_that_asks_for_a_sign_in_still_does_and_lets_people_in_after_it(bool proxySaysHttps)
    {
        using (var api = await SendAsync(Closed, "/secret", proxySaysHttps, accept: "application/json"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        }

        using var page = await SendAsync(Closed, "/secret", proxySaysHttps);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        var ask = page.Headers.Location!;
        Assert.Equal(Portal, ask.Host);

        // Not signed in: HomePort's own sign-in page, not the app.
        using (var nobody = await SendAsync(Portal, ask.PathAndQuery, proxySaysHttps))
        {
            Assert.Contains("/signin", nobody.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        var user = await _factory.AddUserAsync("reader", GroupLevels.User);
        using var signedIn = await SendAsync(Portal, $"/test/signin?user={user.Id}", proxySaysHttps);
        var session = Cookies(signedIn);
        Assert.Contains("__Host-", session, StringComparison.Ordinal);
        using var back = await SendAsync(Portal, ask.PathAndQuery, proxySaysHttps, session);
        Assert.Equal(Closed, back.Headers.Location!.Host);
        using var arrived = await SendAsync(Closed, back.Headers.Location.PathAndQuery, proxySaysHttps, Cookies(page));
        using var secret = await SendAsync(Closed, "/secret", proxySaysHttps, Cookies(arrived));
        Assert.Equal(HttpStatusCode.OK, secret.StatusCode);

        // One app's cookie is nothing to HomePort's own pages.
        using var account = await SendAsync(Portal, "/account", proxySaysHttps, Cookies(arrived));
        Assert.Equal(HttpStatusCode.Redirect, account.StatusCode);
    }

    [Theory]
    [InlineData(Other)]
    [InlineData("xn--a.example.com")]
    [InlineData("xn--.example.com")]
    [InlineData("xn--99999999999.example.com")]
    // plain.example.com in wide letters, and bücher with a capital, which nothing writes that way.
    [InlineData("xn--mi7cqahkg.example.com")]
    [InlineData("xn--Bcher-2pa.example.com")]
    [InlineData("xn--plain-.example.com")]
    public async Task Another_or_a_broken_name_is_unknown(string host)
    {
        try
        {
            using var answer = await SendAsync(host, "/signin");
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.False(answer.Headers.Contains("Set-Cookie"));
        }
        catch (HttpRequestException e) when (e.InnerException is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } && host != Other)
        {
            // ASP.NET itself closes the connection when it can't read a name, before HomePort sees the request.
        }
    }

    [Fact]
    public async Task Signing_in_returns_to_this_host_and_its_apps_only()
    {
        foreach (var (url, to) in new[]
        {
            ($"https://{Portal}/account", "/account"), ("https://hömepage.example.com/account", "/account"),
            ("https://xn--mnchen-3ya.example.com/", "/"), ($"https://{Portal}.example.net/account", "/"),
        })
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            (http.Request.Scheme, http.Request.Host) = ("https", HostString.FromUriComponent(Portal));
            Assert.Equal(to, await ReturnUrls.ResolveAsync(http, url, new SigninSettings(), Ct));
        }
    }

    [Theory]
    [InlineData("bücher.example.com", "xn--bcher-kva.example.com")]
    [InlineData("BÜCHER.example.com", "xn--bcher-kva.example.com")]
    [InlineData("Example.com.", "Example.com.")]
    [InlineData("[::1]", "[::1]")]
    [InlineData("ｅxample.com", "ｅxample.com")]
    [InlineData("example。com", "example。com")]
    [InlineData("exa\u00admple.com", "exa\u00admple.com")]
    [InlineData("xn--ü.example", "xn--ü.example")]
    [InlineData("-bücher.example", "-bücher.example")]
    [InlineData(null, "")]
    public void Only_a_name_that_reads_the_same_is_the_same(string? name, string ascii) => Assert.Equal(ascii, HostNames.Ascii(name));

    [Fact]
    public void The_port_stays()
    {
        var request = new DefaultHttpContext().Request;
        request.Host = HostString.FromUriComponent(App + ":8443");
        Assert.Equal((App, App + ":8443"), (request.HostName(), request.Authority()));
        request.Host = new HostString("[::1]", 8080);
        Assert.Equal(("[::1]", "[::1]:8080"), (request.HostName(), request.Authority()));
    }

    // Stands for anything the proxy might refuse that the check of each app didn't see.
    private sealed class RefuseAll : IProxyConfigFilter
    {
        public bool On { get; set; }

        public ValueTask<ClusterConfig> ConfigureClusterAsync(ClusterConfig cluster, CancellationToken cancel) =>
            On ? throw new InvalidOperationException("Refused by the test.") : ValueTask.FromResult(cluster);

        public ValueTask<RouteConfig> ConfigureRouteAsync(RouteConfig route, ClusterConfig? cluster, CancellationToken cancel) => ValueTask.FromResult(route);
    }

    private static string Cookies(HttpResponseMessage response) =>
        string.Join("; ", (response.Headers.TryGetValues("Set-Cookie", out var set) ? set : []).Select(cookie => cookie.Split(';')[0]).Where(cookie => !cookie.EndsWith('=')));

    // As a proxy with https in front of it sends them. Some don't say that it was https.
    private async Task<HttpResponseMessage> SendAsync(string host, string path, bool saysHttps = true, string? cookies = null, string accept = "text/html")
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_http, path));
        request.Headers.Host = host;
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "10.250.80.1");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        request.Headers.Add("Accept", accept);
        if (saysHttps)
        {
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        if (!string.IsNullOrEmpty(cookies))
        {
            request.Headers.Add("Cookie", cookies);
        }

        return await client.SendAsync(request, Ct);
    }
}
