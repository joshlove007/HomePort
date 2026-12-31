using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Tests.Monitors;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Ship;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Ship;

public sealed class ShipWidgetTests : IDisposable
{
    private const string Token = "synthetic-ship-metrics-token-0123456789";
    private const string Type = ShipWidget.TypeId;

    private readonly MonitorTestApp _app = new(ShipFeed.ClientName, TimeSpan.FromMinutes(2));

    private readonly SaveAfterSectionRead _reads = new();

    // HomePort's clock and the shared reading's: standing still until a test moves it, in a time zone where it's about
    // noon, so moving it on a little never crosses midnight.
    private readonly ManualTimers _clock = NoonClock();

    private (double SignIns, double Resets) _counters = (17, 2);

    private readonly UpstreamCache<ShipReading> _cache;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ManualTimers NoonClock()
    {
        var now = DateTimeOffset.UtcNow;
        var offset = TimeSpan.FromMinutes(Math.Round((TimeSpan.FromHours(12) - now.TimeOfDay).TotalMinutes));
        offset = offset > TimeSpan.FromHours(12) ? offset - TimeSpan.FromDays(1) : offset < TimeSpan.FromHours(-12) ? offset + TimeSpan.FromDays(1) : offset;
        return new ManualTimers { StoppedAt = now, Zone = TimeZoneInfo.CreateCustomTimeZone("Noon", offset, "Noon", "Noon") };
    }

    public ShipWidgetTests()
    {
        _app.Upstream.Respond = request =>
            request.RequestUri!.AbsolutePath == "/ship/metrics" && request.Headers.Authorization?.ToString() == "Bearer " + Token
                ? FakeUpstream.Text(Metrics(_counters.SignIns, _counters.Resets))
                : FakeUpstream.Status(HttpStatusCode.Unauthorized);
        _cache = new UpstreamCache<ShipReading>(_clock);
        _app.Configure = services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(_cache);
            services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(_reads));
        };
    }

    public void Dispose() => _app.Dispose();

    /// <summary>A page shaped like SHIP's /metrics, with made-up numbers.</summary>
    private static string Metrics(double signIns, double resets, string connected = "1") => string.Join('\n',
        "# HELP ship_sign_ins_total Sign-ins the portal saw the broker answer, by method and outcome.",
        "# TYPE ship_sign_ins_total counter",
        $"ship_sign_ins_total{{method=\"password\",outcome=\"success\"}} {signIns - 5}",
        "ship_sign_ins_total{method=\"password\",outcome=\"next_step\"} 4",
        "ship_sign_ins_total{method=\"password\",outcome=\"refused\"} 9",
        "ship_sign_ins_total{method=\"entra\",outcome=\"success\"} 3",
        "ship_sign_ins_total{method=\"authenticator\",outcome=\"success\"} 2",
        "ship_sign_ins_total{method=\"authenticator\",outcome=\"error\"} 1",
        "# TYPE ship_recovery_resets_total counter",
        $"ship_recovery_resets_total{{outcome=\"success\"}} {resets}",
        "ship_recovery_resets_total{outcome=\"refused\"} 6",
        // Recovery proofs, not resets: never counted.
        "ship_recoveries_total{method=\"email_code\",outcome=\"success\"} 30",
        "ship_recoveries_total{method=\"authenticator\",outcome=\"next_step\"} 8",
        "ship_broker_request_duration_seconds_bucket{le=\"0.005\"} 3",
        "ship_broker_request_duration_seconds_sum 0.25",
        "# TYPE ship_broker_connected gauge",
        $"ship_broker_connected {connected}",
        "# TYPE ship_active_sessions gauge",
        "ship_active_sessions 12",
        "ship_broker_counters_available 1",
        "ship_mail_sends_total{outcome=\"success\"} 40",
        string.Empty);

    private static ShipSettings Settings(Action<ShipSettings>? change = null)
    {
        var settings = new ShipSettings { Url = "http://ship.lan:8080/ship" };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(ShipSettings? settings = null, string? token = Token, int groupId = GroupLevels.Admin)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(ShipSettings.Section, settings ?? Settings());
        if (token is not null)
        {
            await _app.SetSecretAsync(ShipSettings.TokenSecret, token);
        }
    }

    private static async Task<(HttpStatusCode Status, JsonElement Data, string Body)> CardAsync(HttpClient client)
    {
        var (status, body) = await MonitorTestApp.CardAsync(client, Type);
        return (status, status == HttpStatusCode.OK ? JsonElement.Parse(body) : default, body);
    }

    private static Dictionary<string, string> Lines(JsonElement data) =>
        data.GetProperty("lines").EnumerateArray().ToDictionary(line => line.GetProperty("label").GetString()!, line => line.GetProperty("value").GetString()!);

    [Fact]
    public void The_parser_reads_ships_names_and_leaves_out_what_is_missing()
    {
        var full = ShipClient.Parse(Metrics(17, 2))!;
        var partial = ShipClient.Parse("ship_broker_connected 0\nship_recovery_resets_total{outcome=\"refused\"} 3")!;

        Assert.Equal(new ShipMetrics(true, 12, 17, 2), full);
        Assert.Equal(new ShipMetrics(false, null, null, null), partial);
        Assert.Null(ShipClient.Parse(Metrics(17, 2, connected: "NaN"))!.BrokerConnected);
        Assert.Null(ShipClient.Parse("process_cpu_seconds_total 1\nmonitor_status{monitor_name=\"x\"} 1"));
        Assert.Null(ShipClient.Parse("<html><body>Sign in</body></html>"));
    }

    [Fact]
    public void Counts_add_up_what_the_counters_grew_by_and_a_restart_never_goes_negative()
    {
        var counts = new ShipDailyCounts();
        var start = new DateTimeOffset(2026, 3, 10, 9, 0, 0, TimeSpan.Zero);

        var first = counts.Observe("a", 100, 7, start, TimeZoneInfo.Utc);
        var grew = counts.Observe("a", 103, 7, start.AddMinutes(1), TimeZoneInfo.Utc);
        var restarted = counts.Observe("a", 2, 1, start.AddMinutes(2), TimeZoneInfo.Utc);
        var after = counts.Observe("a", 4, null, start.AddMinutes(3), TimeZoneInfo.Utc);
        var elsewhere = counts.Observe("b", 500, 50, start.AddMinutes(4), TimeZoneInfo.Utc);

        Assert.Equal(new ShipCount(0, start, false), first.SignIns);
        Assert.Equal(new ShipCount(3, start, false), grew.SignIns);
        Assert.Equal(new ShipCount(5, start, true), restarted.SignIns);
        Assert.Equal(new ShipCount(1, start, true), restarted.Resets);
        Assert.Equal(new ShipCount(7, start, true), after.SignIns);
        Assert.Null(after.Resets);
        Assert.Equal(new ShipCount(0, start.AddMinutes(4), false), elsewhere.SignIns);
    }

    [Fact]
    public void A_day_starts_from_the_last_reading_before_midnight_and_says_so_when_that_was_long_before()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+2", TimeSpan.FromHours(2), "Test+2", "Test+2");
        // 23:57 and 00:30 local time (UTC+2).
        var lateNight = new DateTimeOffset(2026, 3, 10, 23, 57, 0, TimeSpan.FromHours(2));
        var counts = new ShipDailyCounts();
        counts.Observe("a", 40, 1, lateNight, zone);
        var justAfter = counts.Observe("a", 46, 2, lateNight.AddMinutes(33), zone).SignIns!;

        var evening = new DateTimeOffset(2026, 3, 10, 21, 15, 0, TimeSpan.FromHours(2));
        var morning = evening.AddHours(11);
        var gap = new ShipDailyCounts();
        gap.Observe("a", 40, 1, evening, zone);
        var sinceEvening = gap.Observe("a", 41, 1, morning, zone).SignIns!;
        var later = gap.Observe("a", 45, 1, morning.AddDays(2), zone).SignIns!;

        Assert.Equal(new ShipCount(6, null, false), justAfter);
        Assert.Equal("today", ShipCard.Period(justAfter, lateNight.AddMinutes(33), zone));
        Assert.Equal(new ShipCount(1, evening, false), sinceEvening);
        Assert.Equal("since yesterday 21:15", ShipCard.Period(sinceEvening, morning, zone));
        // The last reading is days old: nothing is known about today until now.
        Assert.Equal(new ShipCount(0, morning.AddDays(2), false), later);
        Assert.Equal("since 08:15", ShipCard.Period(later, morning.AddDays(2), zone));
    }

    [Fact]
    public async Task Open_ship_tells_a_docked_ship_it_is_outside_its_tab()
    {
        // The link's address may be another page, and another address than the one HomePort reads from.
        await SetUpAsync(Settings(s => { s.ShowLink = true; s.LinkUrl = "https://ship.example.test/people"; }));
        await _app.SaveAsync(Web.Dock.DockApps.Section, new Web.Dock.DockApps { Apps = { [1] = new() { Origin = "https://ship.example.test" } } });
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var (_, data, _) = await CardAsync(admin);

        Assert.Equal("https://ship.example.test/people?dock_standalone=1", data.GetProperty("link").GetString());
    }

    [Fact]
    public async Task The_card_shows_the_broker_sessions_and_todays_counts_with_the_token_kept_on_the_server()
    {
        await SetUpAsync(Settings(s => { s.ShowLink = true; s.LinkUrl = "https://ship.example.test/"; }));
        using var admin = await _app.UserAsync(GroupLevels.Admin);
        var since = "since " + TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        var (status, data, body) = await CardAsync(admin);
        _counters = (21, 3);
        var cached = await CardAsync(admin);
        _clock.Advance(ShipFeed.CacheFor + TimeSpan.FromSeconds(1));
        var (_, later, laterBody) = await CardAsync(admin);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(data.GetProperty("ok").GetBoolean());
        Assert.Equal("Broker connected", data.GetProperty("broker").GetString());
        Assert.True(data.GetProperty("brokerUp").GetBoolean());
        Assert.Equal("https://ship.example.test/", data.GetProperty("link").GetString());
        Assert.Equal(new Dictionary<string, string>
        {
            ["Active sessions"] = "12",
            ["Sign-ins " + since] = "0",
            ["Password resets " + since] = "0",
        }, Lines(data));
        Assert.Equal(Lines(data), Lines(cached.Data));
        Assert.Equal("4", Lines(later)["Sign-ins " + since]);
        Assert.Equal("1", Lines(later)["Password resets " + since]);
        Assert.Equal(JsonValueKind.Null, later.GetProperty("restarted").ValueKind);
        Assert.Equal(2, _app.Upstream.Requests.Count);
        Assert.All(_app.Upstream.Requests, request => Assert.Equal("Bearer " + Token, request.Headers.Authorization?.ToString()));
        foreach (var text in new[] { body, laterBody })
        {
            Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
            Assert.DoesNotContain("ship.lan", text, StringComparison.Ordinal);
        }

        _app.AssertNotLogged(Token);
    }

    [Fact]
    public async Task Without_a_token_it_relies_on_ships_allowed_networks()
    {
        _app.Upstream.Respond = request => request.Headers.Authorization is null ? FakeUpstream.Text(Metrics(5, 0, connected: "0")) : FakeUpstream.Status(HttpStatusCode.BadRequest);
        await SetUpAsync(token: null);
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var (status, data, _) = await CardAsync(admin);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Broker disconnected", data.GetProperty("broker").GetString());
        Assert.True(data.GetProperty("brokerDown").GetBoolean());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("link").ValueKind);
        Assert.Null(Assert.Single(_app.Upstream.Requests).Headers.Authorization);
    }

    [Fact]
    public async Task Without_a_token_a_refusal_says_ship_wants_one_and_readiness_still_tells_about_the_broker()
    {
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/ship/healthz/ready"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("not ready: broker not connected") }
            : FakeUpstream.Status(HttpStatusCode.Unauthorized);
        await SetUpAsync(token: null);
        using var admin = await _app.UserAsync(GroupLevels.Admin);
        await using var scope = _app.Factory.Services.CreateAsyncScope();

        var data = (await CardAsync(admin)).Data;
        var test = await ShipAdmin.TestAsync(Confirmed.Call(scope.ServiceProvider, new CurrentUser(1, "admin", GroupLevels.Admin, null)), Settings(), SecretStore.Masked, Cancel);

        Assert.Equal("SHIP needs a metrics token", data.GetProperty("stateTitle").GetString());
        Assert.False(data.GetProperty("stateError").GetBoolean());
        Assert.Contains("ship_metrics_token", data.GetProperty("stateHint").GetString(), StringComparison.Ordinal);
        Assert.Equal("Broker disconnected", data.GetProperty("broker").GetString());
        Assert.Equal(["/ship/metrics", "/ship/healthz/ready"], _app.Upstream.Paths.Take(2));
        Assert.All(_app.Upstream.Requests, request => Assert.Null(request.Headers.Authorization));
        Assert.False(test.Ok);
        Assert.StartsWith("SHIP wants a metrics token", test.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "Broker connected")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Broker disconnected")]
    [InlineData(HttpStatusCode.NotFound, null)]
    public async Task With_metrics_off_the_readiness_check_still_tells_about_the_broker(HttpStatusCode ready, string? broker)
    {
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/ship/healthz/ready"
            ? new HttpResponseMessage(ready) { Content = new StringContent(ready == HttpStatusCode.OK ? "ready" : "not ready") }
            : FakeUpstream.Status(HttpStatusCode.NotFound);
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var data = (await CardAsync(admin)).Data;

        Assert.Equal("Turn on metrics in SHIP", data.GetProperty("stateTitle").GetString());
        Assert.Equal(broker, data.GetProperty("broker").GetString());
        Assert.Equal(["/ship/metrics", "/ship/healthz/ready"], _app.Upstream.Paths);
        // The readiness check is open: the token only goes to /metrics.
        Assert.Null(_app.Upstream.Requests[1].Headers.Authorization);
    }

    [Fact]
    public async Task A_refused_token_still_shows_the_broker_from_the_readiness_check_without_the_token()
    {
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/ship/healthz/ready"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ready") }
            : FakeUpstream.Status(HttpStatusCode.Unauthorized);
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var (_, data, body) = await CardAsync(admin);

        Assert.Equal("SHIP refused the metrics token", data.GetProperty("stateTitle").GetString());
        Assert.Equal("Broker connected", data.GetProperty("broker").GetString());
        Assert.Equal(["/ship/metrics", "/ship/healthz/ready"], _app.Upstream.Paths);
        Assert.Equal("Bearer " + Token, _app.Upstream.Requests[0].Headers.Authorization?.ToString());
        Assert.Null(_app.Upstream.Requests[1].Headers.Authorization);
        Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_test_never_sends_a_token_saved_with_a_new_url_to_the_old_one()
    {
        const string Moved = "moved-synthetic-token-0123456789";
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        // Another admin saves a new URL and token right after the test read the saved settings.
        _reads.Arm(ShipSettings.Section, async () =>
        {
            await _app.SaveAsync(ShipSettings.Section, Settings(s => s.Url = "https://elsewhere.test"));
            await _app.SetSecretAsync(ShipSettings.TokenSecret, Moved);
        });

        var test = await ShipAdmin.TestAsync(Confirmed.Call(scope.ServiceProvider, new CurrentUser(1, "admin", GroupLevels.Admin, null)), Settings(), SecretStore.Masked, Cancel);
        await _reads.Saved!;

        Assert.True(test.Ok);
        Assert.Equal("Bearer " + Token, Assert.Single(_app.Upstream.Requests).Headers.Authorization?.ToString());
        Assert.Equal(Moved, await _app.SecretAsync(ShipSettings.TokenSecret));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "SHIP refused the metrics token", true)]
    [InlineData(HttpStatusCode.Forbidden, "SHIP refused the metrics token", true)]
    [InlineData(HttpStatusCode.NotFound, "Turn on metrics in SHIP", false)]
    [InlineData(HttpStatusCode.MovedPermanently, "That address isn't SHIP's metrics", false)]
    public async Task An_answer_that_isnt_metrics_says_what_to_do_and_only_co_admins_see_how(HttpStatusCode answer, string title, bool error)
    {
        _app.Upstream.Respond = _ => FakeUpstream.Status(answer);
        await SetUpAsync(groupId: GroupLevels.User);
        using var admin = await _app.UserAsync(GroupLevels.Admin);
        using var user = await _app.UserAsync();

        var (status, data, body) = await CardAsync(admin);
        var (_, seenByUser, _) = await CardAsync(user);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(data.GetProperty("ok").GetBoolean());
        // Nothing to show is a failure for the header and the Overview, explained by the card's own fields.
        Assert.Equal(error ? HomepageCardFailure.Credentials : HomepageCardFailure.Settings, data.GetProperty("failure").GetString());
        Assert.True(data.GetProperty("failureExplained").GetBoolean());
        Assert.Equal(title, data.GetProperty("stateTitle").GetString());
        Assert.Equal(error, data.GetProperty("stateError").GetBoolean());
        Assert.False(string.IsNullOrEmpty(data.GetProperty("stateHint").GetString()));
        Assert.Equal(title, seenByUser.GetProperty("stateTitle").GetString());
        Assert.Equal(JsonValueKind.Null, seenByUser.GetProperty("stateHint").ValueKind);
        Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
        _app.AssertNotLogged(Token);
    }

    [Fact]
    public async Task The_metrics_off_hint_names_ships_setting()
    {
        _app.Upstream.Respond = _ => FakeUpstream.Status(HttpStatusCode.NotFound);
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        Assert.Contains("Ship__Metrics__Enabled=true", (await CardAsync(admin)).Data.GetProperty("stateHint").GetString(), StringComparison.Ordinal);
        Assert.True(_app.Factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[Type].Failing);
    }

    [Fact]
    public async Task A_readiness_check_that_stalls_keeps_the_metrics_off_message()
    {
        _app.Upstream.Respond = _ => FakeUpstream.Status(HttpStatusCode.NotFound);
        _app.Upstream.StallWhen = request => request.RequestUri!.AbsolutePath == "/ship/healthz/ready";
        _cache.FetchTimeout = TimeSpan.FromMilliseconds(300);
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var (status, data, _) = await CardAsync(admin);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Turn on metrics in SHIP", data.GetProperty("stateTitle").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("broker").ValueKind);
    }

    [Fact]
    public async Task A_reading_from_just_before_midnight_is_not_shown_as_today_after_it()
    {
        var local = TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone);
        _clock.Advance(local.Date.AddDays(1).AddSeconds(-3) - local.DateTime);
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var before = (await CardAsync(admin)).Data;
        _counters = (21, 3);
        _clock.Advance(TimeSpan.FromSeconds(5));
        var after = (await CardAsync(admin)).Data;

        // Still within the reading's few seconds, but a new day: SHIP is read again, and the counter keeps its baseline
        // (taken just before midnight, so the new day's count is whole).
        Assert.Equal(2, _app.Upstream.Requests.Count);
        Assert.Contains(Lines(before).Keys, label => label.StartsWith("Sign-ins since", StringComparison.Ordinal));
        Assert.Equal("4", Lines(after)["Sign-ins today"]);
    }

    [Fact]
    public async Task A_page_that_isnt_ships_metrics_says_so()
    {
        _app.Upstream.Respond = _ => FakeUpstream.Text("# TYPE monitor_status gauge\nmonitor_status{monitor_name=\"x\"} 1\n");
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        Assert.Equal("That address isn't SHIP's metrics", (await CardAsync(admin)).Data.GetProperty("stateTitle").GetString());
    }

    [Theory]
    [InlineData("down")]
    [InlineData("5xx")]
    [InlineData("timeout")]
    public async Task No_answer_is_the_homepages_neutral_cant_reach_and_leaks_nothing(string how)
    {
        switch (how)
        {
            case "down":
                _app.Upstream.Down = true;
                break;
            case "5xx":
                _app.Upstream.Respond = _ => FakeUpstream.Status(HttpStatusCode.ServiceUnavailable);
                break;
            default:
                // What HttpClient throws when its timeout runs out, without waiting for one.
                _app.Upstream.Respond = _ => throw new TaskCanceledException("timed out", new TimeoutException());
                break;
        }

        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var (status, _, body) = await CardAsync(admin);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("SHIP couldn't be reached.", JsonElement.Parse(body).GetProperty("error").GetString());
        Assert.DoesNotContain(Token, body, StringComparison.Ordinal);

        _app.AssertNotLogged(Token);
    }

    [Fact]
    public async Task A_token_file_wins_and_one_that_cant_be_used_is_never_sent()
    {
        var file = Path.Combine(_app.Factory.SecretFilesPath, "ship_metrics_token");
        await File.WriteAllTextAsync(file, Token + "\n", Cancel);
        await SetUpAsync(Settings(s => s.TokenFile = "file:" + file), token: "stored-but-not-used-0123456789");
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var (status, data, _) = await CardAsync(admin);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(data.GetProperty("ok").GetBoolean());
        Assert.Equal("Bearer " + Token, Assert.Single(_app.Upstream.Requests).Headers.Authorization?.ToString());

        // Not a token (it could be any file HomePort can read), then no file at all: nothing goes to SHIP.
        await File.WriteAllTextAsync(file, "<?xml version=\"1.0\"?><key>not a token</key>", Cancel);
        _clock.Advance(ShipFeed.FailureCacheFor + TimeSpan.FromSeconds(1));
        var unusable = await CardAsync(admin);
        File.Delete(file);
        var missing = await CardAsync(admin);

        Assert.Equal("HomePort can't use the metrics token", unusable.Data.GetProperty("stateTitle").GetString());
        Assert.Equal("HomePort can't use the metrics token", missing.Data.GetProperty("stateTitle").GetString());
        Assert.Single(_app.Upstream.Requests);
        Assert.DoesNotContain("not a token", unusable.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_admins_see_it_until_someone_picks_another_group()
    {
        var widget = HomepageWidgets.Discover().Find(Type)!;
        await _app.Factory.UpdateAsync(async db =>
        {
            // As the Homepage page switches on a widget that has no item yet, keeping the row's group.
            var row = new WidgetRow(Type, widget.Title, widget, null, null, AdminStatus.Off);
            Assert.Null(await HomepageWidgetRows.SaveItem(row, true, row.GroupId, _clock)(db, new CurrentUser(1, "admin", GroupLevels.Admin, null)));
        });
        await _app.SaveAsync(ShipSettings.Section, Settings());
        await _app.SetSecretAsync(ShipSettings.TokenSecret, Token);
        using var guest = _app.Factory.AnonymousClient();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        Assert.Equal(GroupLevels.Admin, widget.Attribute.DefaultGroupId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CardAsync(guest)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await CardAsync(coAdmin)).Status);
        Assert.Equal(HttpStatusCode.OK, (await CardAsync(admin)).Status);
    }

    [Theory]
    [InlineData("https://ship.example.com", true)]
    [InlineData("https://203.0.113.5:8443/ship", true)]
    [InlineData("http://ship", true)]
    [InlineData("ship:8080", true)]
    [InlineData("http://ship.lan:8080", true)]
    [InlineData("http://ship.home.arpa", true)]
    [InlineData("http://192.168.1.20:8080", true)]
    [InlineData("http://10.0.0.5", true)]
    [InlineData("http://127.0.0.1:5000", true)]
    [InlineData("http://[fd00::5]:8080", true)]
    [InlineData("http://ship.example.com", false)]
    [InlineData("http://203.0.113.5", false)]
    [InlineData("http://169.254.169.254", false)]
    [InlineData("https://169.254.169.254/latest", false)]
    [InlineData("https://[fe80::1]", false)]
    [InlineData("https://224.0.0.1", false)]
    [InlineData("https://0.0.0.0", false)]
    [InlineData("https://user:pass@ship.example.com", false)]
    [InlineData("https://ship.example.com/?token=x", false)]
    [InlineData("ftp://ship.lan", false)]
    public void The_token_only_goes_to_https_or_to_plain_http_on_the_local_network(string url, bool allowed)
    {
        var settings = new ShipSettings { Url = url };

        Assert.Equal(allowed, ShipSettings.UrlProblem(url) is null);
        Assert.Equal(allowed, settings.Server() is not null);
        Assert.Equal(allowed, ShipAdmin.Validate(settings, null) is null);
    }

    [Fact]
    public async Task Saving_keeps_the_token_only_for_the_same_url_and_co_admins_only_change_the_card()
    {
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Task<AdminError?> Save(CurrentUser caller, ShipSettings settings, string? token) =>
            ShipAdmin.SaveAsync(Confirmed.Call(services, caller), settings, token, Cancel);

        Assert.Equal(ShipAdmin.ReenterToken, (await Save(admin, Settings(s => s.Url = "https://elsewhere.test"), SecretStore.Masked))?.Message);
        Assert.Equal(ShipAdmin.ReenterToken, (await ShipAdmin.TestAsync(Confirmed.Call(services, admin), Settings(s => s.Url = "https://elsewhere.test"), SecretStore.Masked, Cancel)).Message);
        Assert.Equal(ShipAdmin.InvalidToken, (await Save(admin, Settings(), "too short"))?.Message);
        Assert.NotNull(await Save(admin, Settings(s => s.Url = "http://ship.example.com"), "a-new-synthetic-token-0123456789"));
        Assert.NotNull(await Save(admin, Settings(s => s.TokenFile = "/run/secrets/ship"), SecretStore.Masked));
        Assert.NotNull(await Save(admin, Settings(s => s.LinkUrl = "javascript:alert(1)"), SecretStore.Masked));
        Assert.NotNull(await Save(admin, Settings(s => s.RefreshMs = 1000), SecretStore.Masked));
        Assert.Empty(_app.Upstream.Requests);

        // A co-admin's URL, token and token file are ignored; the link and refresh are theirs.
        Assert.Null(await Save(coAdmin,
            Settings(s => { s.Url = "https://evil.test"; s.TokenFile = "file:/etc/passwd"; s.ShowLink = true; s.RefreshMs = 30_000; }), "co-admin-synthetic-token-0123456789"));
        var saved = await store.GetAsync<ShipSettings>(ShipSettings.Section, Cancel);
        Assert.Equal(("http://ship.lan:8080/ship", string.Empty, true, 30_000), (saved.Url, saved.TokenFile, saved.ShowLink, saved.RefreshMs));
        Assert.Equal(Token, await secrets.GetAsync(ShipSettings.TokenSecret, Cancel));

        Assert.Null(await Save(admin, Settings(s => s.Url = "https://elsewhere.test"), "a-new-synthetic-token-0123456789"));
        Assert.Equal("a-new-synthetic-token-0123456789", await secrets.GetAsync(ShipSettings.TokenSecret, Cancel));
        Assert.Equal(2, (await _app.Factory.AuditAsync("homepage.update")).Count);
        _app.AssertNotLogged(Token, "a-new-synthetic-token-0123456789");
    }

    [Fact]
    public async Task The_admin_test_uses_the_stored_token_and_says_what_went_wrong()
    {
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);

        var ok = await ShipAdmin.TestAsync(Confirmed.Call(scope.ServiceProvider, admin), Settings(), SecretStore.Masked, Cancel);
        var refused = await ShipAdmin.TestAsync(Confirmed.Call(scope.ServiceProvider, admin), Settings(), "wrong-synthetic-token-0123456789", Cancel);
        _app.Upstream.Respond = _ => FakeUpstream.Status(HttpStatusCode.NotFound);
        var off = await ShipAdmin.TestAsync(Confirmed.Call(scope.ServiceProvider, admin), Settings(), SecretStore.Masked, Cancel);
        _app.Upstream.Down = true;
        var down = await ShipAdmin.TestAsync(Confirmed.Call(scope.ServiceProvider, admin), Settings(), SecretStore.Masked, Cancel);

        Assert.Equal((true, "Connected. SHIP's metrics can be read.", (AdminError?)null), ok);
        Assert.False(refused.Ok);
        Assert.StartsWith("SHIP refused the metrics token", refused.Message, StringComparison.Ordinal);
        Assert.False(off.Ok);
        Assert.Contains("Ship__Metrics__Enabled=true", off.Message, StringComparison.Ordinal);
        Assert.Equal((false, "Can't reach SHIP. Check the URL.", (AdminError?)null), down);
        _app.AssertNotLogged(Token);
    }

    // Save and Test follow the choice for "Tabs and apps", and until it's confirmed nothing is read, sent or saved.
    [Theory]
    [InlineData(nameof(ConfirmChoice.Follow), false, false)]
    [InlineData(nameof(ConfirmChoice.Follow), true, true)]
    [InlineData(nameof(ConfirmChoice.EveryTime), true, false)]
    [InlineData(nameof(ConfirmChoice.Never), false, true)]
    public async Task Another_connection_follows_the_choice_for_tabs_and_apps(string choice, bool inHours, bool passes)
    {
        const string Typed = "another-synthetic-token-0123456789";
        await SetUpAsync();
        var user = await _app.Factory.AddUserAsync("ship-admin", GroupLevels.Admin);
        var admin = new CurrentUser(user.Id, user.Username, GroupLevels.Admin, "ship-admins-session");
        await _app.Factory.UpdateAsync(db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = admin.SessionId!, UserId = user.Id, Created = now.AddHours(-1), LastSeen = now, Expires = now.AddHours(1) });
            // Something to confirm with that the hours below stand for.
            db.Users.Where(u => u.Id == user.Id).ExecuteUpdate(s => s.SetProperty(u => u.PasswordHash, "synthetic"));
            return db.SaveChangesAsync(Cancel);
        });
        var settings = new StepUpSettings { Required = false };
        foreach (var group in Enum.GetValues<ConfirmGroup>())
        {
            // The others are set the other way round, so only this group's choice can decide.
            settings.Choose(group, group == ConfirmGroup.Apps ? Enum.Parse<ConfirmChoice>(choice) : passes ? ConfirmChoice.EveryTime : ConfirmChoice.Never);
        }

        await _app.SaveAsync(StepUpSettings.Section, settings);
        if (inHours)
        {
            await Confirmed.ForHoursAsync(_app.Factory.Services, admin, Cancel);
        }

        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, admin) with { Confirmation = new Confirmation(null) };
        var form = Settings(s => s.Url = "https://elsewhere.test");

        var test = await ShipAdmin.TestAsync(call, form, Typed, Cancel);
        Assert.Equal(passes ? null : ConfirmGroup.Apps, test.Refused?.Ask?.Group);
        Assert.Equal(passes, _app.Upstream.Requests.Count > 0);

        var saved = await ShipAdmin.SaveAsync(call, form, Typed, Cancel);
        Assert.Equal(passes ? null : ConfirmGroup.Apps, saved?.Ask?.Group);
        Assert.Equal(passes ? Typed : Token, await _app.SecretAsync(ShipSettings.TokenSecret));

        // The saved connection never asks.
        Assert.Null((await ShipAdmin.TestAsync(call, passes ? form : Settings(), SecretStore.Masked, Cancel)).Refused);
    }

    [Fact]
    public async Task Testing_another_connection_than_the_saved_one_asks_first_and_is_audited()
    {
        await SetUpAsync();
        Directory.CreateDirectory(_app.Factory.SecretFilesPath);
        var path = Path.Combine(_app.Factory.SecretFilesPath, "ship");
        await File.WriteAllTextAsync(path, Token, Cancel);
        var file = "file:" + path;
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);

        async Task<(bool Ok, string Message, AdminError? Refused)> Test(ShipSettings form, string? token = SecretStore.Masked, bool confirmed = true)
        {
            await using var scope = _app.Factory.Services.CreateAsyncScope();
            var call = AdminCall.ForPage(scope.ServiceProvider, admin);
            return await ShipAdmin.TestAsync(confirmed ? Confirmed.Call(scope.ServiceProvider, admin) : call, form, token, Cancel);
        }

        // The saved connection: no question and no entry, whatever else the form changed.
        Assert.True((await Test(Settings(s => s.ShowLink = true), confirmed: false)).Ok);
        _app.Upstream.Requests.Clear();

        // Another address, file or both: nothing is read, sent or written until it's confirmed.
        Assert.NotNull((await Test(Settings(s => s.TokenFile = file), confirmed: false)).Refused);
        Assert.NotNull((await Test(Settings(s => s.Url = "https://elsewhere.test"), Token, confirmed: false)).Refused);
        Assert.Empty(_app.Upstream.Requests);
        Assert.Empty(await _app.Factory.AuditAsync(ShipAdmin.TestAction));

        // A token typed for the test isn't a saved secret, so there's nothing to write down.
        Assert.Null((await Test(Settings(s => s.Url = "https://elsewhere.test"), Token)).Refused);
        Assert.Empty(await _app.Factory.AuditAsync(ShipAdmin.TestAction));

        Assert.True((await Test(Settings(s => s.TokenFile = file))).Ok);
        Assert.Equal($"SHIP at http://ship.lan:8080/ship, not saved, with the metrics token from {file}",
            Assert.Single(await _app.Factory.AuditAsync(ShipAdmin.TestAction)).Detail);

        // With the file saved: another address needs it set again, and the stored token is another source.
        await _app.SaveAsync(ShipSettings.Section, Settings(s => s.TokenFile = file));
        _app.Upstream.Requests.Clear();
        var moved = await Test(Settings(s => (s.Url, s.TokenFile) = ("https://elsewhere.test", file)));
        Assert.Equal((false, HomePort.Web.Settings.CredentialBindings.ReenterFile("metrics token"), (AdminError?)null), moved);
        Assert.Empty(_app.Upstream.Requests);
        Assert.True((await Test(Settings())).Ok);
        Assert.Contains(await _app.Factory.AuditAsync(ShipAdmin.TestAction), entry => entry.Detail!.EndsWith("with the stored metrics token", StringComparison.Ordinal));
        _app.AssertNotLogged(Token);
    }
}
