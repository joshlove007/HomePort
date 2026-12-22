using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Tabs;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>"Is this tab's app answering?" against a stand-in app: what counts as down, the cache, the limit and who may ask.</summary>
public sealed class TabReachabilityTests : IClassFixture<TabReachabilityTests.Factory>
{
    private readonly Factory _factory;

    public TabReachabilityTests(Factory factory)
    {
        _factory = factory;
        factory.App.Requests.Clear();
        factory.App.Respond = null;
        // A new minute for the limit, and past every tab's last probe.
        factory.Clock.Advance(TimeSpan.FromMinutes(2));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Factory : IDisposable
    {
        public FrameCheckFakeAppTests.FakeFrameApp App { get; } = new();

        public HomePortFactory Host { get; }

        internal ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);

        public Factory() => Host = new HomePortFactory
        {
            TestServices = services => services
                .AddSingleton(new FrameCheckSettings(TimeSpan.FromMilliseconds(500), _ => App))
                .AddSingleton<TimeProvider>(Clock),
        };

        public void Dispose() => Host.Dispose();
    }

    private async Task<Tab> AddTabAsync(string host, int groupId = GroupLevels.User, TabType type = TabType.Iframe, bool enabled = true)
    {
        var tab = new Tab { Name = "Reach " + host, Url = $"https://{host}/web/?token=synthetic", Type = type, Enabled = enabled, GroupId = groupId, Order = 1 };
        await _factory.Host.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        return tab;
    }

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.Host.SignedInClientAsync(await _factory.Host.AddUserAsync("reach-" + Guid.NewGuid().ToString("N")[..8], groupId));

    private static async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> AskAsync(HttpClient client, int tabId, string query = "")
    {
        var response = await client.GetAsync(new Uri(TabsEndpoints.ReachablePath(tabId) + query, UriKind.Relative), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        if (text.Length == 0)
        {
            return (response.StatusCode, default, response);
        }

        using var json = JsonDocument.Parse(text);
        return (response.StatusCode, json.RootElement.Clone(), response);
    }

    private static Task<HttpResponseMessage> Answer(HttpStatusCode status) => Task.FromResult(new HttpResponseMessage(status));

    [Fact]
    public async Task Any_answer_from_the_app_is_up_and_only_the_state_comes_back()
    {
        _factory.App.Respond = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("synthetic login page") };
            response.Headers.TryAddWithoutValidation("Server", "synthetic/1.0");
            return Task.FromResult(response);
        };
        var tab = await AddTabAsync("answers.example.test");
        using var client = await UserAsync();

        var (status, body, response) = await AskAsync(client, tab.Id);

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("{\"state\":\"up\"}", body.GetRawText());
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        }

        var request = Assert.Single(_factory.App.Requests);
        Assert.Equal(HttpMethod.Head, request.Method);
        Assert.Equal("https://answers.example.test/web/?token=synthetic", request.RequestUri!.AbsoluteUri);
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.Null(request.Headers.Authorization);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("bad-gateway")]
    [InlineData("unavailable")]
    public async Task A_refusal_or_a_proxy_saying_the_app_is_gone_is_down(string behaviour)
    {
        _factory.App.Respond = async (_, cancellationToken) =>
        {
            switch (behaviour)
            {
                case "refused":
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "synthetic refusal");
                case "bad-gateway":
                    return new HttpResponseMessage(HttpStatusCode.BadGateway);
                default:
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
        };
        var tab = await AddTabAsync($"{behaviour}.example.test");
        using var client = await UserAsync();

        var started = DateTime.UtcNow;
        var (status, body, response) = await AskAsync(client, tab.Id);
        response.Dispose();

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("{\"state\":\"down\"}", body.GetRawText());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        if (behaviour is "bad-gateway" or "unavailable")
        {
            // A proxy's answer to HEAD gets a second look with GET before the app is called down.
            Assert.Equal<HttpMethod>([HttpMethod.Head, HttpMethod.Get], _factory.App.Requests.Select(r => r.Method));
        }
    }

    [Fact]
    public async Task An_app_that_answers_nothing_in_time_is_unknown_not_down()
    {
        _factory.App.Respond = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        var tab = await AddTabAsync("silent.example.test");
        using var client = await UserAsync();

        var (status, body, response) = await AskAsync(client, tab.Id);
        response.Dispose();

        // A busy app may still be on its way; only a refusal, an unknown name or a proxy's 502-504 is down.
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("{\"state\":\"unknown\"}", body.GetRawText());
    }
    [Fact]
    public async Task An_app_that_refuses_head_is_asked_with_get()
    {
        _factory.App.Respond = (request, _) => Answer(request.Method == HttpMethod.Head ? HttpStatusCode.MethodNotAllowed : HttpStatusCode.OK);
        var tab = await AddTabAsync("no-head.example.test");
        using var client = await UserAsync();

        var (_, body, response) = await AskAsync(client, tab.Id);
        response.Dispose();

        Assert.Equal("up", body.GetProperty("state").GetString());
        Assert.Equal<HttpMethod>([HttpMethod.Head, HttpMethod.Get], _factory.App.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        _factory.App.Respond = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return Task.FromResult(response);
        };
        var tab = await AddTabAsync("redirects.example.test");
        using var client = await UserAsync();

        var (_, body, response) = await AskAsync(client, tab.Id);
        response.Dispose();

        Assert.Equal("up", body.GetProperty("state").GetString());
        Assert.All(_factory.App.Requests, request => Assert.Equal("redirects.example.test", request.RequestUri!.Host));
        Assert.Single(_factory.App.Requests);
    }

    [Fact]
    public async Task Answers_are_kept_for_everyone_and_try_again_asks_afresh_but_not_twice_in_a_row()
    {
        var tab = await AddTabAsync("kept.example.test");
        using var first = await UserAsync();
        using var second = await UserAsync();

        (await AskAsync(first, tab.Id)).Response.Dispose();
        (await AskAsync(second, tab.Id)).Response.Dispose();
        var kept = _factory.App.Requests.Count;
        (await AskAsync(first, tab.Id, "?fresh=1")).Response.Dispose();
        var tooSoon = _factory.App.Requests.Count;
        _factory.Clock.Advance(TabReachability.MinGap);
        (await AskAsync(second, tab.Id, "?fresh=1")).Response.Dispose();

        Assert.Equal(1, kept);
        Assert.Equal(1, tooSoon);
        Assert.Equal(2, _factory.App.Requests.Count);
    }

    [Fact]
    public async Task Guests_cannot_skip_the_kept_answer()
    {
        var tab = await AddTabAsync("guest-fresh.example.test", GroupLevels.Guest);
        using var guest = _factory.Host.AnonymousClient();

        (await AskAsync(guest, tab.Id)).Response.Dispose();
        _factory.Clock.Advance(TabReachability.MinGap);
        (await AskAsync(guest, tab.Id, "?fresh=1")).Response.Dispose();

        Assert.Single(_factory.App.Requests);
    }

    [Theory]
    [InlineData("http://{domain}:8989/")]
    [InlineData("https://{username}.example.test/")]
    [InlineData("https://app.example.test/{username}/")]
    [InlineData("//app.example.test/")]
    [InlineData("/local/app/")]
    public async Task Addresses_the_caller_could_steer_are_never_contacted_and_unknown(string url)
    {
        var tab = new Tab { Name = "Steer " + Guid.NewGuid().ToString("N")[..8], Url = url, Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.Guest, Order = 1 };
        await _factory.Host.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        using var guest = _factory.Host.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(TabsEndpoints.ReachablePath(tab.Id), UriKind.Relative));
        request.Headers.Host = "10.0.0.7";
        request.Headers.Add("X-Forwarded-Host", "10.0.0.7");

        using var response = await guest.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"state\":\"unknown\"}", await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(_factory.App.Requests);
    }
    [Fact]
    public async Task Only_iframe_tabs_the_caller_can_see_are_checked()
    {
        var adminsOnly = await AddTabAsync("admins.example.test", GroupLevels.Admin);
        var off = await AddTabAsync("off.example.test", enabled: false);
        var newWindow = await AddTabAsync("window.example.test", type: TabType.NewWindow);
        var members = await AddTabAsync("members.example.test");
        var everyone = await AddTabAsync("everyone.example.test", GroupLevels.Guest);
        using var user = await UserAsync();
        using var guest = _factory.Host.AnonymousClient();

        var statuses = new List<HttpStatusCode>();
        foreach (var (client, id) in new[] { (user, adminsOnly.Id), (user, off.Id), (user, newWindow.Id), (user, 999_999), (guest, members.Id) })
        {
            var (status, _, response) = await AskAsync(client, id);
            response.Dispose();
            statuses.Add(status);
        }

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.NotFound, status));
        Assert.Empty(_factory.App.Requests);
        var (guestStatus, body, guestResponse) = await AskAsync(guest, everyone.Id);
        guestResponse.Dispose();
        Assert.Equal(HttpStatusCode.OK, guestStatus);
        Assert.Equal("up", body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_address_is_always_the_tabs_own()
    {
        var tab = await AddTabAsync("own.example.test");
        using var client = await UserAsync();

        (await AskAsync(client, tab.Id, "?url=https%3A%2F%2Felsewhere.example.test%2F&fresh=1")).Response.Dispose();

        Assert.Equal("own.example.test", Assert.Single(_factory.App.Requests).RequestUri!.Host);
    }

    [Fact]
    public async Task Each_caller_starts_only_so_many_checks_a_minute()
    {
        var tabs = new List<Tab>();
        for (var i = 0; i <= TabReachability.ChecksPerMinute; i++)
        {
            tabs.Add(await AddTabAsync($"limited-{i}.example.test"));
        }

        using var busy = await UserAsync();
        using var other = await UserAsync();

        foreach (var tab in tabs.Take(TabReachability.ChecksPerMinute))
        {
            var (status, _, response) = await AskAsync(busy, tab.Id);
            response.Dispose();
            Assert.Equal(HttpStatusCode.OK, status);
        }

        var (limited, body, limitedResponse) = await AskAsync(busy, tabs[^1].Id);
        limitedResponse.Dispose();
        var (otherStatus, _, otherResponse) = await AskAsync(other, tabs[^1].Id);
        otherResponse.Dispose();
        _factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var (nextMinute, _, nextResponse) = await AskAsync(busy, tabs[0].Id);
        nextResponse.Dispose();

        Assert.Equal(HttpStatusCode.TooManyRequests, limited);
        Assert.False(body.TryGetProperty("state", out _));
        Assert.Equal(HttpStatusCode.OK, otherStatus);
        Assert.Equal(HttpStatusCode.OK, nextMinute);
        Assert.Equal(TabReachability.ChecksPerMinute + 2, _factory.App.Requests.Count);
    }

    [Fact]
    public async Task The_limit_counts_a_bounded_number_of_callers_a_minute()
    {
        var reachability = _factory.Host.Services.GetRequiredService<TabReachability>();
        var app = new Uri("https://bounded.example.test/");

        for (var i = 0; i < TabReachability.MaxCallers; i++)
        {
            Assert.NotNull(await reachability.CheckAsync(1_000_000 + i, app, $"guest:caller-{i}", fresh: false, Ct));
        }

        var newcomer = await reachability.CheckAsync(2_000_000, app, "guest:newcomer", fresh: false, Ct);
        var known = await reachability.CheckAsync(2_000_001, app, "guest:caller-0", fresh: false, Ct);
        _factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var nextMinute = await reachability.CheckAsync(2_000_002, app, "guest:newcomer", fresh: false, Ct);

        Assert.Null(newcomer);
        Assert.NotNull(known);
        Assert.NotNull(nextMinute);
    }

    [Theory]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff:eeee:dddd:cccc", true)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7", true)]
    [InlineData("203.0.113.7", "203.0.113.8", false)]
    public void Guests_on_one_ipv6_network_share_a_budget(string a, string b, bool same) =>
        Assert.Equal(same, TabReachability.CallerKey(null, IPAddress.Parse(a)) == TabReachability.CallerKey(null, IPAddress.Parse(b)));
}
/// <summary>The reachability check with HomePort's real handler: loopback and metadata addresses are never contacted.</summary>
public sealed class TabReachabilityAddressTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public TabReachabilityAddressTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Loopback_and_metadata_addresses_are_not_contacted_and_are_unknown()
    {
        using var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = true;
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Tab[] tabs =
        [
            new() { Name = "Loop v4", Url = $"http://127.0.0.1:{port}/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User },
            new() { Name = "Loop name", Url = $"http://localhost:{port}/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User },
            new() { Name = "Loop v6", Url = $"http://[::1]:{port}/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User },
            new() { Name = "Metadata", Url = "http://169.254.169.254/latest/meta-data/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User },
        ];
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(tabs);
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("reach-ssrf", GroupLevels.User));

        foreach (var tab in tabs)
        {
            var body = await client.GetStringAsync(new Uri(TabsEndpoints.ReachablePath(tab.Id), UriKind.Relative), Ct);

            // Contacting the metadata address here would time out, which reads as down. Unknown lets portal.js offer a
            // way out if the app (on this machine, say) never shows.
            Assert.Equal("{\"state\":\"unknown\"}", body);
        }

        Assert.False(listener.Pending());
    }
}
