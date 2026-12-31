using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Plugins.Speedtest;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class SpeedtestTests : IClassFixture<HomePortFactory>
{
    private const string Api = SpeedtestEndpoints.BasePath;

    private readonly HomePortFactory _factory;

    public SpeedtestTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task ConfigureAsync(HomePortFactory factory, bool enabled, int menuGroupId = GroupLevels.CoAdmin) =>
        factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System)
            .SaveAsync(SpeedtestSettings.Section, new SpeedtestSettings { Enabled = enabled, MenuGroupId = menuGroupId }, Ct));

    private async Task<HttpClient> TesterAsync(int groupId = GroupLevels.CoAdmin)
    {
        await ConfigureAsync(_factory, enabled: true);
        return AsSpeedtestClient(await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("tester"), groupId)));
    }

    private static Uri Path(string path) => new(path, UriKind.Relative);

    private static HttpClient AsSpeedtestClient(HttpClient client)
    {
        client.DefaultRequestHeaders.Add(SpeedtestAccess.ClientHeader, "1");
        return client;
    }

    private static void AssertNoCache(HttpResponseMessage response)
    {
        var cache = response.Headers.CacheControl!;
        Assert.True(cache.NoStore && cache.NoCache && cache.MustRevalidate && cache.NoTransform);
        Assert.Equal(TimeSpan.Zero, cache.MaxAge);
        Assert.Contains("no-cache", response.Headers.Pragma.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Garbage_streams_random_megabytes_without_compression_or_caching()
    {
        using var client = await TesterAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, Path($"{Api}/garbage?ckSize=2"));
        request.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br");

        using var response = await client.SendAsync(request, Ct);
        var body = await response.Content.ReadAsByteArrayAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2 * 1024 * 1024, body.Length);
        Assert.Equal(body.Length, response.Content.Headers.ContentLength);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        AssertNoCache(response);
        Assert.Equal("no", response.Headers.GetValues("X-Accel-Buffering").Single());

        // Random bytes don't compress: gzip can't make them meaningfully smaller.
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            await gzip.WriteAsync(body, Ct);
        }

        Assert.True(compressed.Length > body.Length * 0.99, $"Compressed to {compressed.Length} of {body.Length} bytes");
    }

    [Fact]
    public async Task Garbage_defaults_to_four_megabytes()
    {
        using var client = await TesterAsync();

        using var response = await client.GetAsync(Path($"{Api}/garbage"), Ct);

        Assert.Equal(4L * 1024 * 1024, (await response.Content.ReadAsByteArrayAsync(Ct)).Length);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("", 4)]
    [InlineData("abc", 4)]
    [InlineData("0", 4)]
    [InlineData("-3", 4)]
    [InlineData("7", 7)]
    [InlineData("100", 100)]
    [InlineData("101", 100)]
    [InlineData("99999999999", 4)]
    public void Chunk_count_defaults_to_four_and_is_capped_at_one_hundred(string? ckSize, int expected) =>
        Assert.Equal(expected, SpeedtestEndpoints.ChunkCount(ckSize));

    [Fact]
    public async Task Empty_answers_pings_and_discards_uploads_up_to_the_limit()
    {
        using var client = await TesterAsync();

        using var ping = await client.GetAsync(Path($"{Api}/empty"), Ct);
        using var upload = await client.PostAsync(Path($"{Api}/empty"), new ByteArrayContent(new byte[1024 * 1024]), Ct);

        foreach (var response in new[] { ping, upload })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
            AssertNoCache(response);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Uploads_over_the_limit_are_refused(bool sendLength)
    {
        using var client = await TesterAsync();
        var data = new byte[SpeedtestEndpoints.MaxUploadBytes + 1];
        HttpContent content = sendLength ? new ByteArrayContent(data) : new StreamContent(new MemoryStream(data));
        if (!sendLength)
        {
            content.Headers.ContentLength = null;
        }

        using (content)
        using (var response = await client.PostAsync(Path($"{Api}/empty"), content, Ct))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("/garbage")]
    [InlineData("/empty")]
    [InlineData("/ip")]
    [InlineData("/results")]
    public async Task Endpoints_need_a_signed_in_caller_within_the_plugin_group(string path)
    {
        await ConfigureAsync(_factory, enabled: true, menuGroupId: GroupLevels.PowerUser);
        using var guest = AsSpeedtestClient(_factory.AnonymousClient());
        using var user = AsSpeedtestClient(await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("user"), GroupLevels.User)));
        using var power = AsSpeedtestClient(await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("power"), GroupLevels.PowerUser)));

        using var asGuest = await guest.GetAsync(Path(Api + path), Ct);
        using var asUser = await user.GetAsync(Path(Api + path), Ct);
        using var asPower = await power.GetAsync(Path(Api + path), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, asGuest.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, asUser.StatusCode);
        Assert.Equal(HttpStatusCode.OK, asPower.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/garbage?ckSize=1", HttpStatusCode.OK)]
    [InlineData("GET", "/empty", HttpStatusCode.OK)]
    [InlineData("POST", "/empty", HttpStatusCode.OK)]
    [InlineData("POST", "/results", HttpStatusCode.Created)]
    public async Task Bandwidth_endpoints_need_the_speedtest_header(string method, string path, HttpStatusCode allowed)
    {
        using var client = await TesterAsync();
        client.DefaultRequestHeaders.Remove(SpeedtestAccess.ClientHeader);
        HttpRequestMessage Request() => new(new HttpMethod(method), Path(Api + path))
        {
            Content = method == "POST" ? JsonContent.Create(new { downloadMbps = 1, uploadMbps = 1, pingMs = 1, jitterMs = 1 }) : null,
        };

        using (var request = Request())
        using (var response = await client.SendAsync(request, Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using (var request = Request())
        {
            request.Headers.Add(SpeedtestAccess.ClientHeader, "1");
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(allowed, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("https://elsewhere.example", null)]
    [InlineData(null, "cross-site")]
    [InlineData(null, "same-site")]
    public async Task Results_from_another_origin_are_refused(string? origin, string? fetchSite)
    {
        using var client = await TesterAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, Path($"{Api}/results"))
        {
            Content = JsonContent.Create(new { downloadMbps = 1, uploadMbps = 1, pingMs = 1, jitterMs = 1 }),
        };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Everything_is_404_while_the_plugin_is_off()
    {
        using var factory = new HomePortFactory();
        using var admin = AsSpeedtestClient(await factory.SignedInClientAsync(await factory.AddUserAsync("off-admin", GroupLevels.Admin)));

        foreach (var path in new[] { $"{Api}/garbage", $"{Api}/empty", $"{Api}/ip", $"{Api}/results", SpeedtestPageRoute })
        {
            using var response = await admin.GetAsync(Path(path), Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        var home = await admin.GetStringAsync(Path("/"), Ct);
        Assert.DoesNotContain("Test server speed", home, StringComparison.Ordinal);
    }

    private const string SpeedtestPageRoute = "/plugins/speedtest";

    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5")]
    [InlineData("::ffff:192.168.1.20", "192.168.1.20 (private network)")]
    [InlineData("127.0.0.1", "127.0.0.1 (localhost)")]
    public async Task Ip_shows_the_connection_address_and_ignores_client_supplied_headers(string remote, string expected)
    {
        using var client = await TesterAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, Path($"{Api}/ip"));
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, remote);
        request.Headers.Add("Client-IP", "198.51.100.1");
        request.Headers.Add("X-Real-IP", "198.51.100.2");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(expected, await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("203.0.113.77", "203.0.113.0/24")]
    [InlineData("::ffff:10.1.2.3", "10.1.2.0/24")]
    [InlineData("2001:db8:1234:5678::1", "2001:db8:1234::/48")]
    public void Stored_addresses_keep_only_the_network(string address, string expected) =>
        Assert.Equal(expected, SpeedtestClient.Network(IPAddress.Parse(address)));

    [Fact]
    public async Task Results_are_saved_for_the_caller_with_the_network_only()
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("saver"), GroupLevels.Admin);
        await ConfigureAsync(_factory, enabled: true);
        using var client = AsSpeedtestClient(await _factory.SignedInClientAsync(user));
        using var request = new HttpRequestMessage(HttpMethod.Post, Path($"{Api}/results"))
        {
            Content = JsonContent.Create(new { downloadMbps = 941.256, uploadMbps = 512.5, pingMs = 1.234, jitterMs = 0.5 }),
        };
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "203.0.113.77");

        using var response = await client.SendAsync(request, Ct);
        var saved = Assert.Single(await _factory.QueryAsync(db => db.SpeedtestResults.Where(r => r.UserId == user.Id).ToListAsync(Ct)));
        var history = JsonElement.Parse(await client.GetStringAsync(Path($"{Api}/results"), Ct));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(user.Username, saved.Username);
        Assert.Equal("203.0.113.0/24", saved.ClientNetwork);
        Assert.Equal(941.26, saved.DownloadMbps);
        Assert.Equal(512.5, saved.UploadMbps);
        Assert.Equal(1.23, saved.PingMs);
        Assert.Equal(0.5, saved.JitterMs);
        Assert.Equal(941.26, Assert.Single(history.EnumerateArray()).GetProperty("downloadMbps").GetDouble());
    }

    [Theory]
    [InlineData(-1, 10, 1, 1)]
    [InlineData(10, 2_000_000, 1, 1)]
    [InlineData(10, 10, 100_000, 1)]
    public async Task Results_out_of_range_are_refused(double down, double up, double ping, double jitter)
    {
        using var client = await TesterAsync();

        using var response = await client.PostAsJsonAsync(Path($"{Api}/results"), new { downloadMbps = down, uploadMbps = up, pingMs = ping, jitterMs = jitter }, Ct);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Each_user_keeps_only_their_newest_results()
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("busy"), GroupLevels.Admin);
        var other = await _factory.AddUserAsync(CompatCalls.Unique("other"), GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            db.SpeedtestResults.Add(new SpeedtestResult { UserId = other.Id, Time = DateTime.UtcNow, DownloadMbps = 1 });
            for (var i = 0; i < SpeedtestHistory.KeepPerUser; i++)
            {
                db.SpeedtestResults.Add(new SpeedtestResult { UserId = user.Id, Time = DateTime.UtcNow, DownloadMbps = i });
            }

            await db.SaveChangesAsync(Ct);
        });
        await ConfigureAsync(_factory, enabled: true);
        using var client = AsSpeedtestClient(await _factory.SignedInClientAsync(user));

        using var response = await client.PostAsJsonAsync(Path($"{Api}/results"), new { downloadMbps = 999, uploadMbps = 1, pingMs = 1, jitterMs = 1 }, Ct);
        var kept = await _factory.QueryAsync(db => db.SpeedtestResults.Where(r => r.UserId == user.Id).Select(r => r.DownloadMbps).ToListAsync(Ct));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(SpeedtestHistory.KeepPerUser, kept.Count);
        Assert.Contains(999, kept);
        Assert.DoesNotContain(0, kept);
        Assert.Equal(1, await _factory.QueryAsync(db => db.SpeedtestResults.CountAsync(r => r.UserId == other.Id, Ct)));
    }

    [Fact]
    public async Task Overlapping_saves_for_one_user_all_succeed_and_keep_the_cap()
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("rush"), GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            for (var i = 0; i < SpeedtestHistory.KeepPerUser; i++)
            {
                db.SpeedtestResults.Add(new SpeedtestResult { UserId = user.Id, Time = DateTime.UtcNow, DownloadMbps = i });
            }

            await db.SaveChangesAsync(Ct);
        });
        var sessionId = await AddSessionAsync(user);
        // Straight to the save, each in its own scope like separate requests: over HTTP the overlap is too rare to test.
        const int saves = 40;
        await Task.WhenAll(Enumerable.Range(1, saves).Select(i => Task.Run(async () =>
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            Assert.True(await SpeedtestHistory.AddAsync(
                scope.ServiceProvider.GetRequiredService<HomePortDb>(),
                new SpeedtestResult { UserId = user.Id, Time = DateTime.UtcNow, DownloadMbps = 1000 + i },
                sessionId,
                DateTime.UtcNow,
                Ct));
        }, Ct)));
        var kept = await _factory.QueryAsync(db => db.SpeedtestResults.Where(r => r.UserId == user.Id).Select(r => r.DownloadMbps).ToListAsync(Ct));

        Assert.Equal(SpeedtestHistory.KeepPerUser, kept.Count);
        Assert.All(Enumerable.Range(1, saves), i => Assert.Contains(1000 + i, kept));
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("other user")]
    [InlineData("deleted user")]
    public async Task A_save_is_refused_when_the_session_no_longer_belongs_to_the_caller(string change)
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("gone"), GroupLevels.Admin);
        var other = await _factory.AddUserAsync(CompatCalls.Unique("new-owner"), GroupLevels.Admin);
        var sessionId = await AddSessionAsync(user);
        // What an import or an admin can do between the request's sign-in check and its save.
        await _factory.UpdateAsync(async db =>
        {
            switch (change)
            {
                case "revoked":
                    await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct);
                    break;
                case "other user":
                    await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.UserId, other.Id), Ct);
                    break;
                default:
                    await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(Ct);
                    break;
            }
        });

        await using var scope = _factory.Services.CreateAsyncScope();
        var saved = await SpeedtestHistory.AddAsync(
            scope.ServiceProvider.GetRequiredService<HomePortDb>(),
            new SpeedtestResult { UserId = user.Id, Time = DateTime.UtcNow, DownloadMbps = 5 },
            sessionId,
            DateTime.UtcNow,
            Ct);

        Assert.False(saved);
        Assert.Equal(0, await _factory.QueryAsync(db => db.SpeedtestResults.CountAsync(r => r.UserId == user.Id || r.UserId == other.Id, Ct)));
    }

    private async Task<string> AddSessionAsync(User user)
    {
        var id = Guid.NewGuid().ToString("N");
        await _factory.UpdateAsync(db =>
        {
            db.Sessions.Add(new Session { Id = id, UserId = user.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1), LastSeen = DateTime.UtcNow });
            return db.SaveChangesAsync(Ct);
        });
        return id;
    }

    [Fact]
    public async Task The_page_and_menu_entry_follow_the_plugin_group()
    {
        await ConfigureAsync(_factory, enabled: true, menuGroupId: GroupLevels.PowerUser);
        using var guest = _factory.AnonymousClient();
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("page-user"), GroupLevels.User));
        using var power = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("page-power"), GroupLevels.PowerUser));

        using var asGuest = await guest.GetAsync(Path(SpeedtestPageRoute), Ct);
        using var asUser = await user.GetAsync(Path(SpeedtestPageRoute), Ct);
        var page = await power.GetStringAsync(Path(SpeedtestPageRoute), Ct);
        Assert.Matches("<h1 id=\"[^\"]+\">Speed test</h1>", page);

        Assert.Equal(HttpStatusCode.Redirect, asGuest.StatusCode);
        Assert.Equal("/signin?rd=%2Fplugins%2Fspeedtest", asGuest.Headers.Location?.PathAndQuery);
        Assert.Equal(HttpStatusCode.Forbidden, asUser.StatusCode);
        Assert.DoesNotContain("data-speedtest", await asUser.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Contains("data-speedtest", page, StringComparison.Ordinal);
        Assert.Contains("js/speedtest", page, StringComparison.Ordinal);
        Assert.Contains("Test server speed", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Test server speed", await user.GetStringAsync(Path("/"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_internal_speedtest_tab_shows_the_test_in_the_portal()
    {
        Assert.Equal(TabKind.Speedtest, PortalMenu.KindOf(TabType.Internal, SpeedtestPageRoute));
        await _factory.UpdateAsync(db =>
        {
            db.Tabs.Add(new Tab { Name = "Speed check", Url = SpeedtestPageRoute, Type = TabType.Internal, Enabled = true, GroupId = GroupLevels.User });
            return db.SaveChangesAsync(Ct);
        });
        using var client = await TesterAsync();

        var html = await client.GetStringAsync(Path("/tab/Speed%20check"), Ct);

        Assert.Contains("data-speedtest", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_speedtest_tab_while_the_plugin_is_off_is_an_empty_state_for_co_admins_and_gone_for_everyone_else()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Tabs.Add(new Tab { Name = "Speed off", Url = SpeedtestPageRoute, Type = TabType.Internal, Enabled = true, GroupId = GroupLevels.User });
            return db.SaveChangesAsync(Ct);
        });
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("off-coadmin"), GroupLevels.CoAdmin));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("off-user"), GroupLevels.User));
        await ConfigureAsync(_factory, enabled: false);
        try
        {
            var asCoAdmin = await coAdmin.GetStringAsync(Path("/tab/Speed%20off"), Ct);
            using var asUser = await user.GetAsync(Path("/tab/Speed%20off"), Ct);
            var userHome = await user.GetStringAsync(Path("/"), Ct);

            Assert.Contains("class=\"hp-empty\" data-hp-empty", asCoAdmin, StringComparison.Ordinal);
            Assert.Contains("The speed test is turned off. Turn it on to let people measure their connection to HomePort.", asCoAdmin, StringComparison.Ordinal);
            Assert.Contains("<a class=\"hp-button\" href=\"/admin/plugins/speedtest\">Speed test settings</a>", asCoAdmin, StringComparison.Ordinal);
            Assert.DoesNotContain("data-speedtest", asCoAdmin, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, asUser.StatusCode);
            Assert.DoesNotContain("Speed off", userHome, StringComparison.Ordinal);
        }
        finally
        {
            await ConfigureAsync(_factory, enabled: true);
        }

        Assert.Contains("data-hp-tab=\"Speed off\"", await user.GetStringAsync(Path("/"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_speedtest_tabs_get_unique_ids_and_one_script()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Tabs.Add(new Tab { Name = "Speed one", Url = SpeedtestPageRoute, Type = TabType.Internal, Enabled = true, GroupId = GroupLevels.User });
            db.Tabs.Add(new Tab { Name = "Speed two", Url = SpeedtestPageRoute, Type = TabType.Internal, Enabled = true, GroupId = GroupLevels.User });
            return db.SaveChangesAsync(Ct);
        });
        using var client = await TesterAsync();

        var html = await client.GetStringAsync(Path("/tab/Speed%20one"), Ct);
        var ids = Regex.Matches(html, "\\sid=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();

        Assert.True(Regex.Count(html, "data-speedtest[\\s>]") >= 2);
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Single(Regex.Matches(html, "<script[^>]*js/speedtest"));
        Assert.Single(Regex.Matches(html, "<link[^>]*css/speedtest"));
    }

    [Fact]
    public async Task Admin_page_renders_for_co_admins_and_is_in_the_plugins_menu()
    {
        using var coAdmin = await TesterAsync(GroupLevels.CoAdmin);
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("admin-user"), GroupLevels.User));

        using var allowed = await coAdmin.GetAsync(Path("/admin/plugins/speedtest"), Ct);
        using var denied = await user.GetAsync(Path("/admin/plugins/speedtest"), Ct);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("Recent results", await allowed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(HomePort.Web.Components.Admin.AdminNav.Items, item => item.Href == "/admin/plugins/speedtest" && item.Group == "Plugins");
    }
}
