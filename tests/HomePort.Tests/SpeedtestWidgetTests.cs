using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Speedtest;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Speedtest;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

public sealed class SpeedtestWidgetTests : IDisposable
{
    private const string TrackerUrl = "http://speedtest.test/tracker";

    // Synthetic answers in the two shapes the spec mentions: the original tracker (strings, stats, "max") and newer forks.
    private const string ClassicBody = """
        {"method":"get latest speedtest","data":{"id":7,"ping":"12.5","download":"512.34","upload":"48.1","server_name":"Example","created_at":"2026-12-18 05:00:00"},
         "average":{"ping":"13.0","download":"500.0","upload":"45.0"},"max":{"ping":"20","download":"600","upload":"50"},"minimum":{"ping":"9","download":"400","upload":"40"}}
        """;

    private static string ForkBody(int id, double download) =>
        $$$"""{"message":"ok","data":{"id":{{{id}}},"ping":9.1,"download":{{{download.ToString(CultureInfo.InvariantCulture)}}},"upload":41.7,"failed":false,"created_at":"2026-12-18T05:00:00.000000Z"}}""";

    private readonly FakeTracker _tracker = new();
    private readonly ManualClock _clock = new();
    private readonly HomePortFactory _factory;

    public SpeedtestWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(SpeedtestFeed.ClientName, tls))
                        .ConfigurePrimaryHttpMessageHandler(() => new FakeTrackerHandler(_tracker));
                }

                services.AddSingleton(provider => new SpeedtestFeed(_clock, provider.GetRequiredService<ILogger<SpeedtestFeed>>()));
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task The_compat_route_returns_the_latest_result_in_organizrs_shape()
    {
        await SetUpAsync(GroupLevels.Guest, new SpeedtestSettings { Url = TrackerUrl + "/", Header = "Internet", HeaderToggle = false });
        _tracker.Respond = _ => Json(ClassicBody);
        using var guest = _factory.AnonymousClient();

        using var response = await guest.GetAsync(new Uri("/api/v2/homepage/speedtest/data", UriKind.Relative), Cancel);
        var envelope = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)).GetProperty("response");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true });
        Assert.Equal("success", envelope.GetProperty("result").GetString());
        var data = envelope.GetProperty("data");
        Assert.Equal("512.34", data.GetProperty("data").GetProperty("current").GetProperty("download").GetString());
        Assert.Equal("Example", data.GetProperty("data").GetProperty("current").GetProperty("server_name").GetString());
        Assert.Equal("500.0", data.GetProperty("data").GetProperty("average").GetProperty("download").GetString());
        Assert.Equal("600", data.GetProperty("data").GetProperty("maximum").GetProperty("download").GetString());
        Assert.Equal("400", data.GetProperty("data").GetProperty("minimum").GetProperty("download").GetString());
        Assert.Equal("Internet", data.GetProperty("options").GetProperty("title").GetString());
        Assert.False(data.GetProperty("options").GetProperty("titleToggle").GetBoolean());

        var request = Assert.Single(_tracker.Requests);
        Assert.Equal("http://speedtest.test/tracker/api/speedtest/latest", request.Url);
        Assert.Equal("application/json", request.Accept);
    }

    [Fact]
    public async Task The_compat_route_answers_the_gate_and_upstream_failures_like_organizr()
    {
        using var guest = _factory.AnonymousClient();
        const string path = "/api/v2/homepage/speedtest/data";

        (await CompatCalls.GetAsync(guest, path)).AssertError(HttpStatusCode.Conflict, "homepageSpeedtestEnabled module is not enabled");

        await SetUpAsync(GroupLevels.User, new SpeedtestSettings());
        (await CompatCalls.GetAsync(guest, path)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");

        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-user", GroupLevels.User));
        (await CompatCalls.GetAsync(user, path)).AssertError(HttpStatusCode.UnprocessableEntity, "speedtestURL was not supplied");

        await SaveSettingsAsync(new SpeedtestSettings { Url = TrackerUrl });
        _tracker.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        (await CompatCalls.GetAsync(user, path)).AssertError(HttpStatusCode.Conflict, SpeedtestWidget.ConnectionError);

        _clock.Advance(SpeedtestFeed.FailureCacheFor);
        _tracker.Respond = _ => throw new HttpRequestException($"Connection refused ({TrackerUrl})");
        (await CompatCalls.GetAsync(user, path)).AssertError(HttpStatusCode.InternalServerError, SpeedtestWidget.ConnectionError);
        Assert.DoesNotContain(_factory.Logs.Entries, entry => entry.Level >= LogLevel.Warning && entry.Message.Contains("speedtest.test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_card_shows_the_latest_result_stats_and_a_chart_of_distinct_tests()
    {
        await SetUpAsync(GroupLevels.User, new SpeedtestSettings { Url = TrackerUrl });
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-card", GroupLevels.User));
        _tracker.Respond = _ => Json(ClassicBody);

        var first = await CardAsync(user);
        Assert.Equal("Speedtest", first.GetProperty("title").GetString());
        Assert.True(first.GetProperty("showTitle").GetBoolean());
        Assert.Equal("512", first.GetProperty("download").GetString());
        Assert.Equal("48.1", first.GetProperty("upload").GetString());
        Assert.Equal("12.5", first.GetProperty("ping").GetString());
        Assert.Equal("2026-12-18T05:00:00.0000000+00:00", first.GetProperty("testedAt").GetString());
        Assert.Equal(["Average", "Maximum", "Minimum"], first.GetProperty("stats").EnumerateArray().Select(s => s.GetProperty("label").GetString()));
        Assert.False(first.GetProperty("chart").GetProperty("show").GetBoolean());

        // The same test again doesn't add a point; a new one does.
        _clock.Advance(SpeedtestFeed.CacheFor);
        await CardAsync(user);
        _clock.Advance(SpeedtestFeed.CacheFor);
        _tracker.Respond = _ => Json(ForkBody(8, 930.12));
        var second = await CardAsync(user);

        Assert.Equal("930", second.GetProperty("download").GetString());
        Assert.Empty(second.GetProperty("stats").EnumerateArray());
        var chart = second.GetProperty("chart");
        Assert.True(chart.GetProperty("show").GetBoolean());
        Assert.Equal(2, chart.GetProperty("tests").GetInt32());
        Assert.Equal("930", chart.GetProperty("peak").GetString());
        Assert.Equal(2, chart.GetProperty("download").GetString()!.Split(' ').Length);
        Assert.Equal(3, _tracker.Requests.Count);
        Assert.DoesNotContain("speedtest.test", second.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_url_the_card_shows_each_callers_own_plugin_results()
    {
        await SetUpAsync(GroupLevels.Guest, new SpeedtestSettings());
        var alice = await _factory.AddUserAsync("st-alice", GroupLevels.User);
        var bob = await _factory.AddUserAsync("st-bob", GroupLevels.User);
        using var aliceClient = await _factory.SignedInClientAsync(alice);
        using var carol = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-carol", GroupLevels.User));
        using var guest = _factory.AnonymousClient();
        var card = new Uri("/homepage/data/speedtest", UriKind.Relative);
        const string compat = "/api/v2/homepage/speedtest/data";

        // Plugin off: not set up, for everyone.
        using (var off = await aliceClient.GetHomepageDataAsync(card, Cancel))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, off.StatusCode);
        }

        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync("speedtest", new { enabled = true, menuGroupId = GroupLevels.User }, Cancel);
            var start = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
            db.SpeedtestResults.AddRange(
                new SpeedtestResult { Time = start, UserId = alice.Id, Username = alice.Username, ClientNetwork = "198.51.100.0/24", DownloadMbps = 100, UploadMbps = 20, PingMs = 10, JitterMs = 1 },
                new SpeedtestResult { Time = start.AddHours(1), UserId = bob.Id, Username = bob.Username, ClientNetwork = "203.0.113.0/24", DownloadMbps = 777, UploadMbps = 77, PingMs = 7, JitterMs = 1 },
                new SpeedtestResult { Time = start.AddHours(2), UserId = alice.Id, Username = alice.Username, ClientNetwork = "198.51.100.0/24", DownloadMbps = 300, UploadMbps = 40, PingMs = 20, JitterMs = 2 });
            await db.SaveChangesAsync();
        });

        var mine = await CardAsync(aliceClient);
        Assert.Equal("300", mine.GetProperty("download").GetString());
        Assert.Equal("40.0", mine.GetProperty("upload").GetString());
        Assert.Equal("20.0", mine.GetProperty("ping").GetString());
        Assert.Equal("2026-12-18T11:00:00.0000000+00:00", mine.GetProperty("testedAt").GetString());
        Assert.StartsWith("Your connection to HomePort", mine.GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Equal(["200", "300", "100"], mine.GetProperty("stats").EnumerateArray().Select(s => s.GetProperty("download").GetString()));
        Assert.Equal(2, mine.GetProperty("chart").GetProperty("tests").GetInt32());
        Assert.DoesNotContain("777", mine.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100", mine.GetRawText(), StringComparison.Ordinal);

        var empty = await CardAsync(carol);
        Assert.Equal("–", empty.GetProperty("download").GetString());
        Assert.StartsWith("No results yet", empty.GetProperty("note").GetString(), StringComparison.Ordinal);

        // The plugin needs a signed-in caller within its group; the compat route stays the tracker's only.
        using (var anonymous = await guest.GetHomepageDataAsync(card, Cancel))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, anonymous.StatusCode);
        }

        (await CompatCalls.GetAsync(aliceClient, compat)).AssertError(HttpStatusCode.UnprocessableEntity, "speedtestURL was not supplied");
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("speedtest", new { enabled = true, menuGroupId = GroupLevels.PowerUser }, Cancel));
        using (var outside = await aliceClient.GetHomepageDataAsync(card, Cancel))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, outside.StatusCode);
        }

        Assert.Empty(_tracker.Requests);

        // A tracker URL wins over the plugin.
        await SaveSettingsAsync(new SpeedtestSettings { Url = TrackerUrl });
        _tracker.Respond = _ => Json(ClassicBody);
        var tracker = await CardAsync(aliceClient);
        Assert.Equal("512", tracker.GetProperty("download").GetString());
        Assert.Equal(JsonValueKind.Null, tracker.GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task The_plugin_card_is_only_on_the_homepage_of_people_who_may_run_the_test()
    {
        await SetUpAsync(GroupLevels.Guest, new SpeedtestSettings());
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync("speedtest", new { enabled = true, menuGroupId = GroupLevels.User }, Cancel);
        });
        using var guest = _factory.AnonymousClient();
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-home", GroupLevels.User));

        Assert.DoesNotContain("data-hp-widget=\"speedtest\"", await guest.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"speedtest\"", await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Viewers_share_one_upstream_call_per_minute()
    {
        await SetUpAsync(GroupLevels.Guest, new SpeedtestSettings { Url = TrackerUrl });
        _tracker.Respond = _ => Json(ForkBody(1, 100));
        using var guest = _factory.AnonymousClient();

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => CompatCalls.GetAsync(guest, "/api/v2/homepage/speedtest/data")));
        await CardAsync(guest);
        Assert.Single(_tracker.Requests);

        _clock.Advance(SpeedtestFeed.CacheFor);
        await CardAsync(guest);
        Assert.Equal(2, _tracker.Requests.Count);
    }

    [Fact]
    public async Task The_data_route_gives_403_to_signed_in_callers_and_502_when_the_tracker_fails()
    {
        await SetUpAsync(GroupLevels.PowerUser, new SpeedtestSettings { Url = TrackerUrl });
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-low", GroupLevels.User));
        using var power = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-power", GroupLevels.PowerUser));
        var path = new Uri("/homepage/data/speedtest", UriKind.Relative);
        _tracker.Respond = _ => Json("<html>sign in</html>", "text/html");

        using (var forbidden = await user.GetHomepageDataAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        using var failed = await power.GetHomepageDataAsync(path, Cancel);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Equal("Speedtest couldn't be reached.", JsonElement.Parse(await failed.Content.ReadAsStringAsync(Cancel)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_card_renders_with_its_title_and_the_settings_page_is_for_co_admins()
    {
        await SetUpAsync(GroupLevels.Guest, new SpeedtestSettings { Url = TrackerUrl, Header = "Line speed", HeaderToggle = false, RefreshMs = 600_000 });
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var guest = _factory.AnonymousClient();
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-co", GroupLevels.CoAdmin));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("st-plain", GroupLevels.User));

        var page = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        Assert.Contains("data-hp-widget=\"speedtest\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"600000\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-attr=\"points:chart.download\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-show=\"showTitle\" hidden>Line speed</h2>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("speedtest.test", page, StringComparison.Ordinal);

        using var allowed = await coAdmin.GetAsync(new Uri(SpeedtestWidget.SettingsPath, UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri(SpeedtestWidget.SettingsPath, UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("Speedtest-Tracker address", await allowed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == SpeedtestWidget.SettingsPath).Group);
    }

    [Fact]
    public async Task Saving_checks_the_values_and_keeps_the_certificate_options_from_co_admins()
    {
        var admin = await _factory.AddUserAsync("st-admin", GroupLevels.Admin);
        var co = await _factory.AddUserAsync("st-coadmin", GroupLevels.CoAdmin);
        var adminCaller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var coCaller = new CurrentUser(co.Id, co.Username, GroupLevels.CoAdmin, null);
        await SaveSettingsAsync(new SpeedtestSettings { Url = TrackerUrl, DisableCertCheck = true });

        Assert.NotNull(SpeedtestRules.Check(new SpeedtestSettings { Url = "ftp://files.lan" }));
        Assert.NotNull(SpeedtestRules.Check(new SpeedtestSettings { RefreshMs = 1000 }));
        Assert.NotNull(SpeedtestRules.Check(new SpeedtestSettings { Header = new string('x', SpeedtestRules.MaxHeaderLength + 1) }));
        Assert.Null(SpeedtestRules.Check(new SpeedtestSettings { RefreshMs = 0 }));

        await _factory.UpdateAsync(db => SpeedtestRules.SaveAsync(db, TimeProvider.System, coCaller,
            new SpeedtestSettings { Url = " https://speedtest.example ", Header = " Speed ", DisableCertCheck = false, UseCustomCertificate = true, RefreshMs = 60_000 }, Cancel));
        var saved = await ReadSettingsAsync();
        Assert.Equal("https://speedtest.example", saved.Url);
        Assert.Equal("Speed", saved.Header);
        Assert.Equal(60_000, saved.RefreshMs);
        Assert.True(saved.DisableCertCheck);
        Assert.False(saved.UseCustomCertificate);
        Assert.Single(await _factory.AuditAsync("homepage.update"));

        await _factory.UpdateAsync(db => SpeedtestRules.SaveAsync(db, TimeProvider.System, adminCaller,
            new SpeedtestSettings { Url = TrackerUrl, DisableCertCheck = false, UseCustomCertificate = true }, Cancel));
        saved = await ReadSettingsAsync();
        Assert.False(saved.DisableCertCheck);
        Assert.True(saved.UseCustomCertificate);
    }

    [Fact]
    public async Task The_connection_test_reports_without_exception_text()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var clients = scope.ServiceProvider.GetRequiredService<IntegrationClients>();
        var settings = new SpeedtestSettings { Url = TrackerUrl };

        _tracker.Respond = _ => Json(ForkBody(3, 250.4));
        Assert.Equal((true, "Connected. Latest test: 250 Mbit/s down, 41.7 Mbit/s up."), await SpeedtestRules.TestAsync(clients, settings, Cancel));

        _tracker.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        Assert.Contains("401", (await SpeedtestRules.TestAsync(clients, settings, Cancel)).Message, StringComparison.Ordinal);

        _tracker.Respond = _ => throw new HttpRequestException(HttpRequestError.NameResolutionError, $"No such host {TrackerUrl}");
        Assert.Equal((false, "Couldn't find that host name."), await SpeedtestRules.TestAsync(clients, settings, Cancel));

        Assert.False((await SpeedtestRules.TestAsync(clients, new SpeedtestSettings(), Cancel)).Ok);
    }

    [Fact]
    public void Chart_points_and_values_are_scaled_and_formatted()
    {
        Assert.Equal("0,31 50,16 100,1", SpeedtestView.Points([0, 50, 100], 100));
        Assert.Equal(string.Empty, SpeedtestView.Points([10], 10));
        Assert.Equal("0,31 100,31", SpeedtestView.Points([0, 0], 0));
        Assert.Equal("12.3", SpeedtestView.Format(12.34));
        Assert.Equal("930", SpeedtestView.Format(930.12));
        Assert.Equal("–", SpeedtestView.Format(null));

        var body = JsonElement.Parse("""{"data":{"a":"1.5","b":2,"c":"fast","d":null}}""").GetProperty("data");
        Assert.Equal(1.5, SpeedtestView.Number(body, "a"));
        Assert.Equal(2, SpeedtestView.Number(body, "b"));
        Assert.Null(SpeedtestView.Number(body, "c"));
        Assert.Null(SpeedtestView.Number(body, "d"));
        Assert.Null(SpeedtestView.PointOf(JsonElement.Parse("""{"data":{"id":1,"download":0,"upload":0,"failed":true}}""")));
    }

    [Fact]
    public async Task A_viewer_who_leaves_does_not_cancel_the_shared_fetch_for_the_others()
    {
        var answer = new TaskCompletionSource();
        var cancelled = false;
        _tracker.Delay = async token =>
        {
            try
            {
                await answer.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
        };
        _tracker.Respond = _ => Json(ForkBody(5, 300));
        var feed = _factory.Services.GetRequiredService<SpeedtestFeed>();
        var clients = _factory.Services.GetRequiredService<IntegrationClients>();
        var server = SpeedtestFeed.ServerFor(new SpeedtestSettings { Url = TrackerUrl })!;
        using var firstViewer = new CancellationTokenSource();
        using var waiterWhoLeaves = new CancellationTokenSource();

        var first = feed.GetAsync(clients, server, firstViewer.Token);
        var second = feed.GetAsync(clients, server, Cancel);
        var third = feed.GetAsync(clients, server, waiterWhoLeaves.Token);
        await firstViewer.CancelAsync();
        await waiterWhoLeaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        answer.SetResult();

        Assert.Equal(SpeedtestOutcome.Ok, (await second).Outcome);
        Assert.False(cancelled);
        Assert.Single(_tracker.Requests);
    }

    [Fact]
    public async Task A_shared_fetch_that_runs_too_long_is_a_cached_failure()
    {
        using var feed = new SpeedtestFeed(new ManualClock(), _factory.Services.GetRequiredService<ILogger<SpeedtestFeed>>()) { FetchTimeout = TimeSpan.FromMilliseconds(200) };
        _tracker.Delay = token => Task.Delay(Timeout.Infinite, token);
        var clients = _factory.Services.GetRequiredService<IntegrationClients>();
        var server = SpeedtestFeed.ServerFor(new SpeedtestSettings { Url = TrackerUrl })!;

        var reading = await feed.GetAsync(clients, server, Cancel);
        var again = await feed.GetAsync(clients, server, Cancel);

        Assert.Equal(SpeedtestOutcome.Unreachable, reading.Outcome);
        Assert.Same(reading, again);
        Assert.Single(_tracker.Requests);
    }

    [Fact]
    public async Task A_tracker_that_stalls_after_the_headers_times_out_and_frees_the_feed()
    {
        // The fetch's own timeout runs on a timer the test fires once the client's body read stalls, and the request
        // timeout is far away, so how fast a busy machine sends the headers doesn't matter.
        var clock = new ManualTimers { StoppedAt = DateTimeOffset.UtcNow };
        var calls = 0;
        var body = new BodyWatch();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var tracker = builder.Build();
        tracker.MapGet("/api/speedtest/latest", async (HttpContext http) =>
        {
            http.Response.ContentType = "application/json";
            if (Interlocked.Increment(ref calls) > 1)
            {
                await http.Response.WriteAsync(ForkBody(8, 321.5), http.RequestAborted);
                return;
            }

            // The first call sends the headers and part of the body, then never finishes it.
            await http.Response.WriteAsync("{\"data\":", http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            await Task.Delay(Timeout.Infinite, http.RequestAborted);
        });
        await tracker.StartAsync(Cancel);
        var url = tracker.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        using var factory = new HomePortFactory
        {
            TestServices = services =>
            {
                services
                    .Configure<IntegrationHttpOptions>(options => options.RequestTimeout = IntegrationHttp.MaxTimeout)
                    .AddSingleton(provider => new SpeedtestFeed(clock, provider.GetRequiredService<ILogger<SpeedtestFeed>>()));
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(SpeedtestFeed.ClientName, tls)).AddHttpMessageHandler(() => new WatchingHandler(body));
                }
            },
        };
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "speedtest", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync(SpeedtestWidget.SettingsSection, new SpeedtestSettings { Url = url, RefreshMs = 1000 }, Cancel);
        });
        using var guest = factory.AnonymousClient();
        guest.Timeout = Timeout.InfiniteTimeSpan;

        var load = guest.GetHomepageDataAsync(new Uri("/homepage/data/speedtest", UriKind.Relative), Cancel);
        // The client got part of the body and is waiting on the rest. The time limit only turns a fetch that failed
        // before getting there into a failure instead of a hang.
        await body.Stalled.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        // The fetch's timeout is on the test's clock, which only the feed has: exactly one timer.
        Assert.Equal(1, clock.Count);
        clock.FireAll();
        // Ended by the fired fetch timeout: the request timeout is two minutes away, and nothing else ends the body (the
        // guard only turns a hang into a failure).
        using (var card = await load.WaitAsync(IntegrationHttp.MaxTimeout / 2, Cancel))
        {
            Assert.Equal(HttpStatusCode.BadGateway, card.StatusCode);
        }

        Assert.True(body.StalledReadCancelled.Task.IsCompleted, "The stalled body read wasn't cancelled.");

        // The feed is free again: once the failure's cache runs out, the next viewer gets a fresh call and its answer.
        clock.Advance(SpeedtestFeed.FailureCacheFor);
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/speedtest/data")).AssertSuccess(null);
        Assert.Equal(2, calls);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await tracker.StopAsync(stop.Token);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    public async Task A_compressed_body_that_does_not_decompress_is_a_cached_failed_answer(string encoding)
    {
        // A real tracker stand-in on loopback, so the response goes through the shared handler's decompression.
        var calls = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var tracker = builder.Build();
        tracker.MapGet("/api/speedtest/latest", async (HttpContext http) =>
        {
            Interlocked.Increment(ref calls);
            http.Response.ContentType = "application/json";
            http.Response.Headers.ContentEncoding = encoding;
            await http.Response.Body.WriteAsync("this is not compressed at all"u8.ToArray());
        });
        await tracker.StartAsync(Cancel);
        var url = tracker.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        using var factory = new HomePortFactory
        {
            TestServices = services => services.AddSingleton(provider => new SpeedtestFeed(_clock, provider.GetRequiredService<ILogger<SpeedtestFeed>>())),
        };
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "speedtest", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync(SpeedtestWidget.SettingsSection, new SpeedtestSettings { Url = url }, Cancel);
        });
        using var guest = factory.AnonymousClient();

        using (var card = await guest.GetHomepageDataAsync(new Uri("/homepage/data/speedtest", UriKind.Relative), Cancel))
        {
            Assert.Equal(HttpStatusCode.BadGateway, card.StatusCode);
        }

        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/speedtest/data")).AssertError(HttpStatusCode.Conflict, SpeedtestWidget.ConnectionError);
        Assert.Equal(1, calls);

        await using var scope = factory.Services.CreateAsyncScope();
        (bool ok, string message) = await SpeedtestRules.TestAsync(scope.ServiceProvider.GetRequiredService<IntegrationClients>(), new SpeedtestSettings { Url = url }, Cancel);
        Assert.False(ok);
        Assert.StartsWith("Speedtest-Tracker answered 200 (OK) without a result.", message, StringComparison.Ordinal);
        Assert.Equal(2, calls);

        await tracker.StopAsync(Cancel);
    }

    [Fact]
    public void Only_json_objects_are_results()
    {
        Assert.Null(SpeedtestClient.Parse("[1,2]"u8.ToArray()));
        Assert.Null(SpeedtestClient.Parse("not json"u8.ToArray()));
        Assert.NotNull(SpeedtestClient.Parse("{}"u8.ToArray()));
    }

    private async Task SetUpAsync(int groupId, SpeedtestSettings settings)
    {
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "speedtest", Enabled = true, Order = 1, RequiredGroupId = groupId });
            await db.SaveChangesAsync();
        });
        await SaveSettingsAsync(settings);
    }

    private Task SaveSettingsAsync(SpeedtestSettings settings) =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(SpeedtestWidget.SettingsSection, settings, Cancel));

    private Task<SpeedtestSettings> ReadSettingsAsync() =>
        _factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<SpeedtestSettings>(SpeedtestWidget.SettingsSection, Cancel));

    private static async Task<JsonElement> CardAsync(HttpClient client)
    {
        using var response = await client.GetHomepageDataAsync(new Uri("/homepage/data/speedtest", UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
    }

    private static HttpResponseMessage Json(string body, string mediaType = "application/json") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>Speedtest-Tracker as the tests need it: a scripted answer and the requests it got.</summary>
    private sealed class FakeTracker
    {
        public ConcurrentQueue<(string Url, string Accept)> RequestLog { get; } = new();

        public IReadOnlyList<(string Url, string Accept)> Requests => [.. RequestLog];

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        /// <summary>Runs before <see cref="Respond"/>, with the request's cancellation token, for answers that take a while.</summary>
        public Func<CancellationToken, Task>? Delay { get; set; }
    }

    private sealed class FakeTrackerHandler(FakeTracker tracker) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            tracker.RequestLog.Enqueue((request.RequestUri!.ToString(), request.Headers.Accept.ToString()));
            if (tracker.Delay is { } delay)
            {
                await delay(cancellationToken);
            }

            return tracker.Respond(request);
        }
    }

    /// <summary>What the speedtest client's body read did: waited after part of the body arrived, and was cancelled there.</summary>
    private sealed class BodyWatch
    {
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource StalledReadCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Hands the client every response body through a <see cref="WatchedStream"/>.</summary>
    private sealed class WatchingHandler(BodyWatch watch) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            response.Content = new WatchedContent(response.Content, watch);
            return response;
        }
    }

    private sealed class WatchedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly BodyWatch _watch;

        public WatchedContent(HttpContent inner, BodyWatch watch)
        {
            (_inner, _watch) = (inner, watch);
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            new WatchedStream(await _inner.ReadAsStreamAsync(cancellationToken), _watch);

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _inner.CopyToAsync(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A body as the client reads it: a read still waiting once some of the body has arrived is a stall.</summary>
    private sealed class WatchedStream(Stream inner, BodyWatch watch) : Stream
    {
        private long _received;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = inner.ReadAsync(buffer, cancellationToken);
            var stalled = _received > 0 && !read.IsCompleted;
            if (stalled)
            {
                watch.Stalled.TrySetResult();
            }

            try
            {
                var count = await read;
                _received += count;
                return count;
            }
            catch (OperationCanceledException) when (stalled)
            {
                watch.StalledReadCancelled.TrySetResult();
                throw;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read asynchronously.");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
