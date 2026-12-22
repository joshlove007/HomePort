using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy;

namespace HomePort.Tests.Gate;

/// <summary>
/// HomePort as the edge: an open-mode app, per-app timeouts, unknown hosts, an alias and the access log on, with a
/// backend app on a loopback port.
/// </summary>
public sealed class GateEdgeFixture : IAsyncLifetime
{
    public const string PublicUrl = "https://portal.example.com";
    public const string Alias = "alias.example.com";

    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    public StringWriter AccessLog { get; } = new();

    public Dictionary<string, int> Apps { get; } = [];

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain), ("HomePort:AdditionalHosts:0", Alias.ToUpperInvariant() + "."), ("HomePort:GateAccessLog", "true")],
        };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        Factory.Services.GetRequiredService<GateAccessLog>().Output = TextWriter.Synchronized(AccessLog);

        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            gate.LanNetworks = ["192.168.0.0/24"];
            await settings.SaveAsync(GateSettings.Section, gate);
            db.GatedApps.AddRange(
                new GatedApp
                {
                    Host = "open.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, MinGroupId = GroupLevels.User,
                    PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Admin }],
                },
                new GatedApp { Host = "slow.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, ActivityTimeoutSeconds = 1200, ConnectTimeoutSeconds = 30 },
                new GatedApp { Host = "plain.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, ActivityTimeoutSeconds = 0 },
                new GatedApp { Host = "quiet.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, SendIdentityHeaders = false },
                new GatedApp
                {
                    Host = "portal.example.com", PathPrefix = "/edgeapp", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open,
                    SameOriginConfirmed = true,
                },
                new GatedApp
                {
                    Host = "portal.example.com", PathPrefix = "/fixapp", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open,
                    SameOriginConfirmed = true, StripPathPrefix = true, FixHttpRedirects = true,
                });
            await db.SaveChangesAsync();
            foreach (var app in await db.GatedApps.ToListAsync())
            {
                Apps[app.Host + app.PathPrefix] = app.Id;
            }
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

public sealed class GateEdgeTests(GateEdgeFixture fixture) : IClassFixture<GateEdgeFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Fact]
    public async Task Open_mode_lets_everyone_in_names_nobody_and_still_strips_homeports_cookies()
    {
        var user = await Factory.AddUserAsync("open-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var session = await SessionCookieAsync(user);

        using var guest = await SendAsync("open.example.com", "/web/index.html", headers: [("Remote-User", "evil")]);
        using var signedIn = await SendAsync("open.example.com", "/web/?h=Set-Cookie:homeport_session=planted&h=Set-Cookie:app=1",
            cookie: $"{session}; app_cookie=keep");
        var guestEcho = await EchoAsync(guest);
        var signedInEcho = await EchoAsync(signedIn);

        Assert.Equal(HttpStatusCode.OK, guest.StatusCode);
        Assert.Null(Header(guestEcho, "remote-user"));
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Null(Header(signedInEcho, "remote-user"));
        Assert.Null(Header(signedInEcho, "remote-email"));
        Assert.Equal("app_cookie=keep", Header(signedInEcho, "cookie"));
        var setCookies = signedIn.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
        Assert.Equal(["app=1"], setCookies);
    }

    [Fact]
    public async Task The_identity_switch_decides_whether_the_app_is_told_who_is_signed_in_and_a_browsers_own_never_passes()
    {
        var admin = await Factory.AddUserAsync("quiet-admin-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var session = await SessionCookieAsync(admin);
        (string, string)[] spoofed = [("Remote-User", "evil"), ("Remote-Groups", "Admin")];

        using var told = await SendAsync("plain.example.com", "/", cookie: session, headers: spoofed);
        using var quiet = await SendAsync("quiet.example.com", "/", cookie: session, headers: spoofed);
        var toldEcho = await EchoAsync(told);
        var quietEcho = await EchoAsync(quiet);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (told.StatusCode, quiet.StatusCode));
        Assert.Equal(admin.Username, Header(toldEcho, "remote-user"));
        Assert.Null(Header(quietEcho, "remote-user"));
        Assert.Null(Header(quietEcho, "remote-groups"));
        Assert.Null(Header(quietEcho, "remote-email"));
        Assert.Null(Header(quietEcho, "remote-name"));
    }

    [Fact]
    public async Task A_path_rule_still_asks_for_sign_in_on_an_open_app_and_names_the_user_there()
    {
        var admin = await Factory.AddUserAsync("open-admin-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var session = await SessionCookieAsync(admin);

        using var guest = await SendAsync("open.example.com", "/admin/settings");
        using var browser = await SendAsync("open.example.com", "/admin", html: true);
        using var allowed = await SendAsync("open.example.com", "/admin", cookie: session);

        Assert.Equal(HttpStatusCode.Unauthorized, guest.StatusCode);
        Assert.Equal(HttpStatusCode.Found, browser.StatusCode);
        Assert.StartsWith(GateEdgeFixture.PublicUrl + "/signin", browser.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(admin.Username, Header(await EchoAsync(allowed), "remote-user"));
    }

    [Fact]
    public void Each_cluster_gets_its_apps_timeouts()
    {
        var config = Factory.Services.GetRequiredService<GateConfig>();
        var lookup = Factory.Services.GetRequiredService<IProxyStateLookup>();
        (TimeSpan? Activity, TimeSpan Connect) Timeouts(string host)
        {
            Assert.True(lookup.TryGetCluster(config.Find(fixture.Apps[host])!.RouteId, out var cluster));
            return (cluster.Model.Config.HttpRequest?.ActivityTimeout, GateProxySetup.GateHttpClientFactory.ConnectTimeout(cluster.Model.Config.Metadata));
        }

        Assert.Equal(((TimeSpan?)TimeSpan.FromSeconds(1200), TimeSpan.FromSeconds(30)), Timeouts("slow.example.com"));
        // A row from before the setting existed (0) gets the defaults.
        Assert.Equal(((TimeSpan?)TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(5)), Timeouts("plain.example.com"));
    }

    [Theory]
    [InlineData("stranger.example.com", "/")]
    [InlineData("stranger.example.com", "/signin")]
    [InlineData("stranger.example.com", "/edgeapp/")]
    [InlineData("portal.example.com.evil.test", "/")]
    [InlineData("stranger.example.com", "/healthz/anything")]
    [InlineData("stranger.example.com", "/.homeport/probe/nonce/extra")]
    public async Task An_unknown_host_gets_a_plain_404_with_nothing_of_homeports(string host, string path)
    {
        using var response = await SendAsync(host, path, html: true);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Not found\n", await response.Content.ReadAsStringAsync(Cancel));
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Theory]
    [InlineData("portal.example.com", "/signin")]
    [InlineData(GateEdgeFixture.Alias, "/signin")]
    [InlineData("localhost", "/signin")]
    [InlineData("127.0.0.1:8080", "/signin")]
    [InlineData("[::1]", "/signin")]
    [InlineData("stranger.example.com", "/healthz")]
    [InlineData("stranger.example.com", "/healthz/ready")]
    public async Task HomePorts_own_names_and_healthz_still_work(string host, string path)
    {
        using var response = await SendAsync(host, path, html: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Forward_auth_the_wildcard_probe_and_path_mode_apps_work_where_they_should()
    {
        var (nonce, secret) = Factory.Services.GetRequiredService<WildcardProbes>().Start();

        // A proxy calls forward auth by an internal name, or with the app's name forwarded.
        using var check = await SendAsync("homeport:8080", "/auth/check?group=4");
        using var compat = await SendAsync("sonarr.example.com", "/api/v2/auth/4");
        using var probe = await SendAsync("hp-probe-1234.example.com", WildcardProbe.PathPrefix + nonce);
        using var pathApp = await SendAsync("portal.example.com", "/edgeapp/web");

        Assert.Equal(HttpStatusCode.Unauthorized, check.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, compat.StatusCode);
        Assert.Equal(secret, await probe.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(HttpStatusCode.OK, pathApp.StatusCode);
        Assert.Equal("/edgeapp/web", (await EchoAsync(pathApp)).GetProperty("path").GetString());
    }

    [Fact]
    public async Task A_path_mode_apps_bare_prefix_sends_page_loads_to_its_folder_with_the_query()
    {
        using var bare = await SendAsync("portal.example.com", "/edgeapp?x=1&y=%2F", html: true);
        using var head = new HttpRequestMessage(HttpMethod.Head, new Uri("/edgeapp", UriKind.Relative));
        head.Headers.Host = "portal.example.com";
        head.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        using var headed = await fixture.Client.SendAsync(head, Cancel);
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri("/edgeapp", UriKind.Relative)) { Content = new StringContent("x") };
        post.Headers.Host = "portal.example.com";
        post.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        using var posted = await fixture.Client.SendAsync(post, Cancel);

        Assert.Equal(HttpStatusCode.Found, bare.StatusCode);
        Assert.Equal("/edgeapp/?x=1&y=%2F", bare.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Found, headed.StatusCode);
        Assert.Equal("/edgeapp/", headed.Headers.Location?.OriginalString);
        // Anything but a page load goes to the app as it is.
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Equal("/edgeapp", (await EchoAsync(posted)).GetProperty("path").GetString());
    }

    [Fact]
    public async Task An_http_redirect_to_homeports_own_host_gets_https_and_the_prefix()
    {
        using var response = await SendAsync("portal.example.com", "/fixapp/web?status=302&h=Location:http://portal.example.com/login%3Fnext%3D%2F");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://portal.example.com/fixapp/login?next=/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task A_proxy_that_names_the_host_only_in_x_forwarded_host_is_refused_with_one_warning()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", GateEdgeFixture.PublicUrl)] };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        async Task<HttpStatusCode> SendAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
            request.Headers.Host = "homeport-internal";
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
            request.Headers.Add("X-Forwarded-Host", "portal.example.com");
            using var response = await client.SendAsync(request, Cancel);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.NotFound, await SendAsync());
        Assert.Equal(HttpStatusCode.NotFound, await SendAsync());
        var warning = Assert.Single(factory.Logs.Entries, e => e.Category == typeof(UnknownHosts).FullName);
        Assert.Contains("X-Forwarded-Host portal.example.com", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_redirect_answer_sends_unknown_hosts_to_the_public_url()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", GateEdgeFixture.PublicUrl), ("HomePort:UnknownHosts", "Redirect")] };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/some/page?x=1", UriKind.Relative));
        request.Headers.Host = "stranger.example.com";

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(GateEdgeFixture.PublicUrl + "/", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task The_access_log_writes_one_json_line_without_query_strings_or_cookies()
    {
        var marker = "/log-" + Guid.NewGuid().ToString("N");
        using var response = await SendAsync("open.example.com", marker + "?apikey=secret-query", cookie: "app_cookie=secret-cookie", clientIp: "192.168.0.50");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsByteArrayAsync(Cancel);

        var line = await WaitForLineAsync(marker);
        using var json = JsonDocument.Parse(line);
        var root = json.RootElement;

        Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
        Assert.DoesNotContain("apikey", line, StringComparison.Ordinal);
        Assert.Equal(
            ["time", "host", "method", "path", "status", "bytes", "durationMs", "client", "lan", "user", "app"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("open.example.com", root.GetProperty("host").GetString());
        Assert.Equal("GET", root.GetProperty("method").GetString());
        Assert.Equal(marker, root.GetProperty("path").GetString());
        Assert.Equal(200, root.GetProperty("status").GetInt32());
        Assert.Equal(body.Length, root.GetProperty("bytes").GetInt64());
        Assert.Equal("192.168.0.50", root.GetProperty("client").GetString());
        Assert.True(root.GetProperty("lan").GetBoolean());
        Assert.Equal("guest", root.GetProperty("user").GetString());
        Assert.Equal(fixture.Apps["open.example.com"], root.GetProperty("app").GetInt32());
    }

    [Fact]
    public void An_access_log_line_escapes_whatever_a_client_put_in_it()
    {
        var line = GateAccessLog.Format(new GateAccessEntry(DateTimeOffset.UnixEpoch, "h\nx", "GET", "/a\r\n{\"forged\":1}", 200, 1, 2, null, false, "bob\u2028", 3));

        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.DoesNotContain('\u2028', line);
        Assert.Equal("/a\r\n{\"forged\":1}", JsonElement.Parse(line).GetProperty("path").GetString());
    }

    private async Task<string> WaitForLineAsync(string marker)
    {
        for (var i = 0; i < 100; i++)
        {
            if (fixture.AccessLog.ToString().Split('\n').FirstOrDefault(l => l.Contains(marker, StringComparison.Ordinal)) is { } line)
            {
                return line;
            }

            await Task.Delay(50, Cancel);
        }

        throw new TimeoutException("No access log line for " + marker);
    }

    private async Task<HttpResponseMessage> SendAsync(string host, string path, string? cookie = null, bool html = false, string clientIp = "203.0.113.9",
        params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd(html ? "text/html" : "application/json");
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        request.Headers.Add("X-Forwarded-For", clientIp);
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }

    private async Task<string> SessionCookieAsync(User user)
    {
        using var response = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        response.EnsureSuccessStatusCode();
        var value = SigninFixture.SetCookies(response).Select(c => c.Split(';')[0].Split('=', 2)).Single(pair => pair[0] == AuthSetup.CookieName)[1];
        // As an https browser sends it to the gate (requests come with X-Forwarded-Proto: https).
        return $"{SessionCookie.SecureName}={value}";
    }

    private static async Task<JsonElement> EchoAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

    private static string? Header(JsonElement echo, string name) =>
        echo.GetProperty("headers").TryGetProperty(name, out var value) ? value.GetString() : null;
}
