using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Tests.Arr;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Calendar;
using HomePort.Web.Homepage.Widgets.Upcoming;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Calendar;

public sealed class CalendarWidgetTests : IDisposable
{
    private const string Token = "s3cr3t-feed-token-0123456789";
    private const string FamilyFeed = "https://cal.test/family.ics?token=" + Token;
    private const string WorkFeed = "https://work.test/work.ics";

    private readonly FakeCalendarServers _servers = new();

    // Shared reads end on timers only the test fires, and the clock stands still, so readings stay cached for the whole
    // test. The apps get a two minute request timeout; iCal feeds keep IcalSource's own cap (IcalSource.RequestTimeout,
    // real time), still far beyond a fake's instant answer, so a busy machine can't fail a feed.
    private readonly ManualTimers _timers = new() { StoppedAt = DateTimeOffset.UtcNow };
    private readonly HomePortFactory _factory;

    // HomePort's clock and time zone when a test sets them (before its first request); otherwise the real ones.
    private ManualTimers? _clock;

    public CalendarWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var name in ArrApp.All.Select(app => app.ClientName).Append(IcalSource.ClientName).Append("sickrage"))
                {
                    foreach (var tls in Enum.GetValues<IntegrationTls>())
                    {
                        services.AddHttpClient(IntegrationHttp.ClientName(name, tls)).ConfigurePrimaryHttpMessageHandler(() => _servers);
                    }
                }

                // A second feed behind SickRage's gate that always throws, for the "one failing feed" test.
                services.AddSingleton(new CalendarFeed("sickrage", "Broken feed", _ => throw new InvalidOperationException("synthetic failure")));

                services.AddSingleton(new IcalFeedCache(_clock ?? _timers));
                if (_clock is not null)
                {
                    services.AddSingleton<TimeProvider>(_clock);
                }

                services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = TimeSpan.FromMinutes(2));
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    public void Dispose()
    {
        _factory.Dispose();
        _servers.Dispose();
    }

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static string Ics(params (string Uid, DateTimeOffset Start, string Summary)[] events) =>
        string.Join("\r\n", ["BEGIN:VCALENDAR", "VERSION:2.0",
            .. events.SelectMany(e => new[] { "BEGIN:VEVENT", $"UID:{e.Uid}", $"DTSTART:{Utc(e.Start)}", $"DTEND:{Utc(e.Start.AddHours(1))}", $"SUMMARY:{e.Summary}", "END:VEVENT" }),
            "END:VCALENDAR"]);

    private async Task SetUpAsync(string? addresses, IEnumerable<IcalFeedSettings>? feeds = null, int groupId = GroupLevels.User, bool enabled = true)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = CalendarWidget.TypeId, Enabled = enabled, Order = 14, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(CalendarSettings.Section, new CalendarSettings { IcalFeeds = [.. feeds ?? []] }, Cancel);
        if (addresses is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(CalendarSettings.IcalSecret, addresses, Cancel);
        }
    }

    private async Task SetAddressesAsync(string addresses)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(CalendarSettings.IcalSecret, addresses, Cancel);
    }

    private async Task SetUpAppAsync(ArrApp app, string host, JsonArray calendar, int groupId = GroupLevels.User, Action<ArrSettings>? change = null)
    {
        _servers.ArrCalendars[host] = calendar.ToJsonString();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = app.CalendarType, Enabled = true, Order = 14, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        var settings = new ArrSettings { Url = $"http://{host}" };
        change?.Invoke(settings);
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(app.Section, settings, Cancel);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(app.TokenSecret, FakeCalendarServers.ApiKey, Cancel);
    }

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("cal"), groupId));

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CardAsync(HttpClient client)
    {
        using var response = await client.GetHomepageDataAsync(new Uri("/homepage/data/calendar", UriKind.Relative), Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, JsonElement.Parse(text.Length == 0 ? "{}" : text));
    }

    private static List<string> Titles(JsonElement events) => [.. events.EnumerateArray().Select(e => e.GetProperty("title").GetString()!)];

    [Fact]
    public void The_widget_is_registered_with_organizrs_keys()
    {
        var widget = HomepageWidgets.Discover().Find("calendar")!;

        Assert.Equal(("homepageCalendarEnabled", "homepage.calendar", "refreshMs", "/admin/homepage/calendar"),
            (widget.EnabledKey, widget.SettingsSection, widget.Attribute.RefreshSetting, widget.Attribute.SettingsPage));
    }

    [Fact]
    public async Task The_routes_run_the_calendar_gate_and_the_ical_route_needs_a_feed()
    {
        using var guest = _factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/calendar")).AssertError(HttpStatusCode.Conflict, "homepageCalendarEnabled module is not enabled");

        await SetUpAsync(addresses: null, groupId: GroupLevels.PowerUser);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/calendar")).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Equal(HttpStatusCode.Forbidden, (await CardAsync(user)).Status);
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/calendar")).AssertError(HttpStatusCode.UnprocessableEntity, "calendariCal was not supplied");

        // An app alone sets the calendar up, but the iCal route still wants a feed.
        await SetUpAppAsync(ArrApp.Sonarr, "sonarr.test", []);
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/calendar")).AssertSuccess(null);
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/ical/calendar")).AssertError(HttpStatusCode.UnprocessableEntity, "calendariCal was not supplied");
    }

    [Theory]
    [InlineData("23:05", "UTC")]
    [InlineData("00:05", "UTC")]
    [InlineData("12:00", "UTC")]
    [InlineData("23:05", "America/Los_Angeles")]
    [InlineData("07:55", "America/Los_Angeles")]
    [InlineData("11:05", "Pacific/Auckland")]
    [InlineData("23:05", "Pacific/Auckland")]
    public async Task The_apps_and_feeds_are_merged_and_sorted_by_start(string utcTime, string zone)
    {
        // A stopped clock at a set time of day (today's UTC date: sign-in wants a clock near the real one), so the
        // order can't depend on when the test runs.
        var now = new DateTimeOffset(DateTime.UtcNow.Date + TimeOnly.Parse(utcTime, CultureInfo.InvariantCulture).ToTimeSpan(), TimeSpan.Zero);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(zone);
        _clock = new ManualTimers { StoppedAt = now, Zone = timeZone };
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);

        // The episode airs in the evening two days on, the album the day after: day by day, whatever the time now.
        var evening = today.AddDays(2).ToDateTime(new TimeOnly(20, 0));
        var airs = new DateTimeOffset(evening, timeZone.GetUtcOffset(evening));
        await SetUpAppAsync(ArrApp.Sonarr, "sonarr.test", [FakeArr.Episode(1, "Synthetic Show", 1, 2, "Second", airs)]);
        await SetUpAppAsync(ArrApp.Radarr, "radarr.test", [FakeArr.Movie(7, "Synthetic Movie", 2026, physical: today.AddDays(4))]);
        await SetUpAppAsync(ArrApp.Lidarr, "lidarr.test", [FakeArr.Album(9, "Synthetic Band", "First Album", today.AddDays(3))]);
        _servers.Feed("cal.test/family.ics", Ics(("dentist", now.AddDays(1), "Dentist"), ("far", now.AddDays(60), "Too far ahead"), ("past", now.AddDays(-2), "Yesterday-ish")));
        await SetUpAsync(FamilyFeed, [new IcalFeedSettings { Name = "Family", Color = CalendarColors.Pink }]);
        using var user = await UserAsync();

        var result = await CompatCalls.GetAsync(user, "/api/v2/homepage/calendar");

        result.AssertSuccess(null);
        var events = result.Data.EnumerateArray().ToList();
        Assert.Equal(["Yesterday-ish", "Dentist", "Synthetic Show", "Synthetic Band", "Synthetic Movie (2026)"], Titles(result.Data));
        Assert.Equal(["ical", "ical", "sonarr", "lidarr", "radarr"], events.Select(e => e.GetProperty("source").GetString()));
        var dentist = events[1];
        Assert.Equal(("event", false), (dentist.GetProperty("kind").GetString(), dentist.GetProperty("allDay").GetBoolean()));
        Assert.StartsWith("ical-0-", dentist.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("Z", dentist.GetProperty("end").GetString(), StringComparison.Ordinal);
        Assert.False(events[2].TryGetProperty("end", out _));
        Assert.Equal(["source", "kind", "id", "title", "subtitle", "start", "allDay", "hasFile", "monitored", "releaseType"], events[2].EnumerateObject().Select(p => p.Name));

        var ical = await CompatCalls.GetAsync(user, "/api/v2/homepage/ical/calendar");
        Assert.Equal(["Yesterday-ish", "Dentist"], Titles(ical.Data));

        var (status, card) = await CardAsync(user);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("month", 1), (card.GetProperty("view").GetString(), card.GetProperty("firstDay").GetInt32()));
        Assert.Equal(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), card.GetProperty("today").GetString());
        Assert.Equal(
            [("sonarr", "Sonarr", CalendarColors.Blue), ("radarr", "Radarr", CalendarColors.Orange), ("lidarr", "Lidarr", CalendarColors.Green), ("ical-0", "Family", CalendarColors.Pink)],
            card.GetProperty("sources").EnumerateArray().Select(s => (s.GetProperty("key").GetString(), s.GetProperty("label").GetString(), s.GetProperty("color").GetString())));
        var row = card.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("title").GetString() == "Dentist");
        Assert.Equal("ical-0", row.GetProperty("source").GetString());
        Assert.False(string.IsNullOrEmpty(row.GetProperty("time").GetString()));
        Assert.Equal(JsonValueKind.Null, card.GetProperty("problem").ValueKind);
        Assert.False(card.TryGetProperty("failure", out _));
    }

    [Fact]
    public async Task Each_source_follows_its_own_group()
    {
        await SetUpAppAsync(ArrApp.Sonarr, "sonarr.test", [FakeArr.Episode(1, "Power Show", 1, 1, "Pilot", Now.AddDays(1))], groupId: GroupLevels.PowerUser);
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        _servers.Feed("work.test/work.ics", Ics(("b", Now.AddHours(26), "Board meeting")));
        await SetUpAsync($"{FamilyFeed},{WorkFeed}",
            [new IcalFeedSettings { Name = "Family" }, new IcalFeedSettings { Name = "Work", GroupId = GroupLevels.CoAdmin }]);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        Assert.Equal(["Family dinner"], Titles((await CompatCalls.GetAsync(user, "/api/v2/homepage/calendar")).Data));
        Assert.Equal(["Power Show", "Family dinner"], Titles((await CompatCalls.GetAsync(power, "/api/v2/homepage/calendar")).Data));
        Assert.Equal(["Power Show", "Board meeting", "Family dinner"], Titles((await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/calendar")).Data));
        Assert.Equal(["Family"], (await CardAsync(user)).Body.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("label").GetString()));

        // A feed nobody here may see isn't even downloaded for them.
        Assert.Equal(1, _servers.Count("work.test"));
    }

    [Fact]
    public async Task Feeds_are_read_within_the_size_and_time_limits_and_shared_between_viewers()
    {
        _servers.Feeds["big.test/stream.ics"] = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new FakeCalendarServers.EndlessContent(3L * 1024 * 1024) };
        _servers.Feeds["big.test/claims.ics"] = _ =>
        {
            var response = FakeCalendarServers.Text("BEGIN:VCALENDAR");
            response.Content.Headers.ContentLength = 64L * 1024 * 1024;
            return response;
        };
        var stall = new FakeCalendarServers.StallingStream();
        _servers.Feeds["slow.test/stall.ics"] = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stall) };
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        // First with a missing feed where the stalled one goes, so the others are read (and kept) before anything
        // stalls: once it does, the stalled read is the only one a fired timeout can end.
        await SetUpAsync($"https://big.test/stream.ics,https://big.test/claims.ics,https://slow.test/missing.ics,{FamilyFeed}");
        using var user = await UserAsync();
        await CardAsync(user);
        await SetAddressesAsync($"https://big.test/stream.ics,https://big.test/claims.ics,https://slow.test/stall.ics,{FamilyFeed}");

        var load = CardAsync(user);
        // The body never ends, so only a timeout can: the test fires the shared read's own once it stalls. Cancellation
        // runs through the linked tokens synchronously, so the stalled read's token is cancelled as soon as it's fired
        // (not only later by the client's real-time request timeout, or by the read's backstop leaving it running). The
        // waits' time limits only turn a read that failed before stalling into a failure instead of a hang.
        await stall.Stalled.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        _timers.FireAll();
        Assert.True(stall.StalledOn.IsCancellationRequested);
        var (status, card) = await load;

        await stall.GaveUp.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["Family dinner"], Titles(card.GetProperty("events")));
        Assert.Equal("3 calendars couldn't be read.", card.GetProperty("problem").GetString());
        Assert.Equal([true, true, true, false], card.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("failed").GetBoolean()));

        await CardAsync(user);
        await CompatCalls.GetAsync(user, "/api/v2/homepage/calendar");
        Assert.Equal(1, _servers.Count("cal.test/family.ics"));
        Assert.Equal(1, _servers.Count("big.test/stream.ics"));
        Assert.Equal(1, _servers.Count("slow.test/stall.ics"));
    }

    [Fact]
    public async Task The_request_timeout_covers_a_body_that_stalls()
    {
        var stall = new FakeCalendarServers.StallingStream();
        _servers.Feeds["slow.test/stall.ics"] = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stall) };
        using var http = new HttpClient(_servers, disposeHandler: false) { Timeout = IntegrationHttp.MinTimeout };

        // HttpClient's own timeout stops at the headers; without the client's, this read would never end (the guard
        // only turns that into a failure instead of a hang).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new IcalClient(http).GetAsync(new Uri("https://slow.test/stall.ics"), null, IcalSource.MaxBytes, Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel));

        // A timeout before the body was read would end it too; the read must have reached the stall and been cancelled there.
        Assert.True(stall.Stalled.Task.IsCompleted, "The read never reached the stalled body.");
        Assert.True(stall.GaveUp.Task.IsCompleted, "The stalled body read wasn't cancelled.");
        Assert.True(stall.StalledOn.IsCancellationRequested);
    }

    [Fact]
    public async Task Feeds_get_no_cookies_and_their_addresses_stay_on_the_server()
    {
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        _servers.Feed("auth.test/basic.ics", Ics(("b", Now.AddHours(31), "Private but shared")));
        await SetUpAsync($"{FamilyFeed},https://alice:pw%2Fsecret@auth.test/basic.ics");
        using var user = await UserAsync();

        var (_, card) = await CardAsync(user);
        var compat = await CompatCalls.GetAsync(user, "/api/v2/homepage/calendar");

        Assert.Equal(["Family dinner", "Private but shared"], Titles(compat.Data));
        Assert.All(_servers.Requests, r => Assert.False(r.Cookie));
        Assert.Contains(_servers.Requests, r => r.Url == $"cal.test/family.ics?token={Token}" && r.Authorization is null);
        Assert.Contains(_servers.Requests, r => r.Url == "auth.test/basic.ics" && r.Authorization == "Basic YWxpY2U6cHcvc2VjcmV0");
        foreach (var text in new[] { card.GetRawText(), compat.Data.GetRawText(), string.Join('\n', _factory.Logs.Entries.Select(e => e.Message)) })
        {
            Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
            Assert.DoesNotContain("pw/secret", text, StringComparison.Ordinal);
            Assert.DoesNotContain("pw%2Fsecret", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Redirects_are_followed_on_the_same_host_only()
    {
        _servers.Feeds["cal.test/old.ics"] = _ => new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("/family.ics?token=" + Token, UriKind.Relative) } };
        _servers.Feeds["cal.test/away.ics"] = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://internal.test/admin") } };
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        await SetUpAsync("http://cal.test/old.ics,https://cal.test/away.ics");
        using var user = await UserAsync();

        var (_, card) = await CardAsync(user);

        Assert.Equal(["Family dinner"], Titles(card.GetProperty("events")));
        Assert.Equal(0, _servers.Count("internal.test"));
        Assert.Equal("Calendar 2 couldn't be read.", card.GetProperty("problem").GetString());
    }

    [Fact]
    public async Task A_shared_read_outlives_the_request_that_started_it()
    {
        using var hold = new ManualResetEventSlim();
        var redirecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _servers.Feeds["cal.test/old.ics"] = _ =>
        {
            redirecting.TrySetResult();
            hold.Wait(Cancel);
            return new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("/family.ics", UriKind.Relative) } };
        };
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        var feed = new IcalFeed(0, "http://cal.test/old.ics", new IcalFeedSettings());
        var window = CalendarWindow.For(Now, TimeZoneInfo.Utc, 14, 14);

        // The first viewer leaves while the feed is still redirecting: their request's scope is gone.
        var request = _factory.Services.CreateAsyncScope();
        using var leaving = new CancellationTokenSource();
        var first = Task.Run(() => IcalSource.ReadAsync(request.ServiceProvider, feed, new CalendarSettings(), window, leaving.Token), Cancel);
        try
        {
            // Guarded: a read that fails before it reaches the redirect never signals, and should fail, not hang.
            await redirecting.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
            await leaving.CancelAsync();
            await request.DisposeAsync();
        }
        finally
        {
            hold.Set();
        }

        // Whether the first viewer saw it end or had already stopped waiting, the read itself carried on.
        var firstOutcome = await first.ContinueWith(t => t.IsCompletedSuccessfully ? t.Result.Outcome : (UpstreamOutcome?)null, TaskScheduler.Default);
        Assert.NotEqual(UpstreamOutcome.Unreachable, firstOutcome);

        await using var next = _factory.Services.CreateAsyncScope();
        var reading = await IcalSource.ReadAsync(next.ServiceProvider, feed, new CalendarSettings(), window, Cancel);

        Assert.Equal(UpstreamOutcome.Ok, reading.Outcome);
        Assert.Equal(["Family dinner"], reading.Events.Select(e => e.Title));
        Assert.Equal(1, _servers.Count("cal.test/old.ics"));
    }

    private const string SickRageKey = "abcdefabcdefabcdefabcdefabcdef12";

    /// <summary>SickRage set up behind a fake SickChill whose future list has one episode today, one in 3 days and one in 60.</summary>
    private async Task SetUpSickRageAsync(int groupId, bool down = false)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, TimeZoneInfo.Local).DateTime);
        object Episode(string show, int days) => new
        {
            airdate = today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            show_name = show,
            season = 1,
            episode = days + 1,
            ep_name = "Synthetic",
            indexerid = 1000 + days,
        };
        var future = JsonSerializer.Serialize(new
        {
            result = "success",
            data = new { today = new[] { Episode("Sick Show", 0) }, soon = new[] { Episode("Soon Show", 3) }, later = new[] { Episode("Far Show", 60) } },
        });
        _servers.Feeds[$"sickchill.test/api/{SickRageKey}/"] = _ => down
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(future, System.Text.Encoding.UTF8, "application/json") };
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = "sickrage", Enabled = true, Order = 14, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync("homepage.sickrage", new ServerListSettings { Url = "http://sickchill.test" }, Cancel);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("homepage.sickrage.token", SickRageKey, Cancel);
    }

    [Fact]
    public async Task Other_apps_calendar_feeds_join_behind_their_own_gate_and_window()
    {
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        await SetUpAsync(FamilyFeed, [new IcalFeedSettings { Name = "Family" }]);
        await SetUpSickRageAsync(GroupLevels.PowerUser);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        // Not allowed to see SickRage's card: its feed is never even read for this caller.
        Assert.Equal(["Family dinner"], Titles((await CompatCalls.GetAsync(user, "/api/v2/homepage/calendar")).Data));
        Assert.Equal(["Family"], (await CardAsync(user)).Body.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("label").GetString()));
        Assert.Equal(0, _servers.Count("sickchill.test"));

        // Allowed: in, trimmed to the calendar's window (the episode 60 days out isn't), with its own colour and label.
        var titles = Titles((await CompatCalls.GetAsync(power, "/api/v2/homepage/calendar")).Data);
        Assert.Contains("Sick Show", titles);
        Assert.Contains("Soon Show", titles);
        Assert.DoesNotContain("Far Show", titles);
        var card = (await CardAsync(power)).Body;
        Assert.Contains(card.GetProperty("sources").EnumerateArray(),
            s => s.GetProperty("key").GetString() == "sickrage" && s.GetProperty("label").GetString() == "SickRage" && s.GetProperty("color").GetString() == CalendarColors.Indigo);
        Assert.Contains(card.GetProperty("events").EnumerateArray(), e => e.GetProperty("source").GetString() == "sickrage");
    }

    [Fact]
    public async Task A_failing_app_feed_doesnt_hide_the_others()
    {
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        await SetUpAsync(FamilyFeed, [new IcalFeedSettings { Name = "Family" }]);
        await SetUpSickRageAsync(GroupLevels.User, down: true);
        using var user = await UserAsync();

        var (status, card) = await CardAsync(user);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["Family dinner"], Titles(card.GetProperty("events")));
        Assert.Equal("SickRage and Broken feed couldn't be read.", card.GetProperty("problem").GetString());
        Assert.Equal(["Family dinner"], Titles((await CompatCalls.GetAsync(user, "/api/v2/homepage/calendar")).Data));
        Assert.DoesNotContain("synthetic failure", string.Join('\n', _factory.Logs.Entries.Select(e => e.Message)), StringComparison.Ordinal);
    }
    [Fact]
    public async Task Nothing_readable_is_a_card_failure_naming_the_sources()
    {
        _servers.Feeds["cal.test/family.ics"] = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await SetUpAsync(FamilyFeed);
        using var user = await UserAsync();

        var (status, card) = await CardAsync(user);
        Assert.Equal((HttpStatusCode.OK, "credentials"), (status, card.GetProperty("failure").GetString()));
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/calendar")).AssertError(HttpStatusCode.Conflict, CalendarCompat.ConnectionError);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(CalendarSettings.IcalSecret, "https://down.test/x.ics", Cancel);
        }

        var (downStatus, down) = await CardAsync(user);
        Assert.Equal((HttpStatusCode.OK, HomepageCardFailure.Unavailable), (downStatus, down.GetProperty("failure").GetString()));
        Assert.Equal(["Calendar 1"], down.GetProperty("failureNames").EnumerateArray().Select(n => n.GetString()));
    }

    [Fact]
    public async Task When_every_source_fails_the_card_names_them_never_their_addresses()
    {
        _servers.Feeds["cal.test/family.ics"] = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        await SetUpAsync($"{FamilyFeed},https://alice:pw%2Fsecret@down.test/holidays.ics",
            [new IcalFeedSettings { Name = "Family" }, new IcalFeedSettings { Name = "Holidays" }]);
        using var user = await UserAsync();

        var (status, card) = await CardAsync(user);

        Assert.Equal((HttpStatusCode.OK, HomepageCardFailure.Unavailable), (status, card.GetProperty("failure").GetString()));
        Assert.Equal(["Family", "Holidays"], card.GetProperty("failureNames").EnumerateArray().Select(n => n.GetString()));
        AssertNoAddresses(card.GetRawText());
    }

    [Fact]
    public async Task With_one_source_up_the_grid_stays_and_the_failed_ones_are_named_under_it()
    {
        _servers.Feed("cal.test/family.ics", Ics(("a", Now.AddHours(30), "Family dinner")));
        _servers.Feeds["work.test/work.ics"] = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await SetUpAsync($"{FamilyFeed},https://alice:pw%2Fsecret@down.test/holidays.ics,{WorkFeed}",
            [new IcalFeedSettings { Name = "Family" }, new IcalFeedSettings { Name = "Holidays" }, new IcalFeedSettings { Name = "Work" }]);
        using var user = await UserAsync();

        var (status, card) = await CardAsync(user);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(card.TryGetProperty("failure", out var failure) && failure.ValueKind != JsonValueKind.Null);
        Assert.Equal(["Family dinner"], Titles(card.GetProperty("events")));
        // Holidays didn't answer; Work refused its address's key, so it needs a look in settings.
        Assert.Equal([("Family", false, false), ("Holidays", true, false), ("Work", true, true)],
            card.GetProperty("sources").EnumerateArray().Select(s => (s.GetProperty("label").GetString()!, s.GetProperty("failed").GetBoolean(), s.GetProperty("fix").GetBoolean())));
        AssertNoAddresses(card.GetRawText());
    }

    private static void AssertNoAddresses(string text)
    {
        foreach (var secret in new[] { Token, "pw/secret", "pw%2Fsecret", "alice", "cal.test", "down.test", "work.test", "https://" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_failed_sources_are_named_in_the_cards_own_words()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HomePort.slnx")))
        {
            root = root.Parent;
        }

        var web = Path.Combine(root!.FullName, "src", "HomePort.Web");
        var chrome = File.ReadAllText(Path.Combine(web, "wwwroot", "js", "homepage.js"));
        var script = File.ReadAllText(Path.Combine(web, "wwwroot", "js", "widgets", "calendar.js"));
        var markup = File.ReadAllText(Path.Combine(web, "Homepage", "Widgets", "Calendar", "CalendarWidget.razor"));

        // Every source down: the card's panel (with its Retry) says "Sonarr and Holidays didn't answer."
        Assert.Contains("throw new CardFailure(data.failure, data.failureNames, explained);", chrome, StringComparison.Ordinal);
        Assert.Contains("case 'unavailable': return { severity: 'warn', text: who ? `${who} didn't answer.`", chrome, StringComparison.Ordinal);
        // Some down: the grid, then one line naming them with its own Retry; no line above the grid.
        Assert.Contains("`${names(quiet)} didn't answer`", script, StringComparison.Ordinal);
        Assert.Contains("unanswered(card, state);", script, StringComparison.Ordinal);
        Assert.Contains("<button type=\"button\" class=\"hp-widget-action hp-cal-retry\" data-hp-retry>Retry</button>", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-text=\"problem\"", markup, StringComparison.Ordinal);
        Assert.True(markup.IndexOf("data-cal-failed", StringComparison.Ordinal) > markup.IndexOf("data-cal-body", StringComparison.Ordinal));
    }
}
