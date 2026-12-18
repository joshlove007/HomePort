using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Arr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Arr;

public sealed class ArrWidgetTests : IDisposable
{
    private readonly FakeArr _arr = new();
    private readonly HomePortFactory _factory;

    public ArrWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var app in ArrApp.All)
                {
                    foreach (var tls in Enum.GetValues<IntegrationTls>())
                    {
                        services.AddHttpClient(IntegrationHttp.ClientName(app.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _arr);
                    }
                }

                // Short, so the stalled-body test doesn't wait half a minute.
                services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = TimeSpan.FromSeconds(1));
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    public void Dispose()
    {
        _factory.Dispose();
        _arr.Dispose();
    }

    private async Task SetUpAsync(ArrApp app, string? url = null, string? token = FakeArr.ApiKey, Action<ArrSettings>? change = null,
        bool calendar = true, bool queue = true, int groupId = GroupLevels.User)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = app.CalendarType, Enabled = calendar, Order = 14, RequiredGroupId = groupId });
        db.HomepageItems.Add(new HomepageItem { Type = app.QueueType, Enabled = queue, Order = 26, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        var settings = new ArrSettings { Url = url ?? UrlOf(app) };
        change?.Invoke(settings);
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(app.Section, settings, Cancel);
        if (token is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(app.TokenSecret, token, Cancel);
        }
    }

    private static string UrlOf(ArrApp app) => app.Id switch { "sonarr" => FakeArr.SonarrUrl, "radarr" => FakeArr.RadarrUrl, _ => FakeArr.LidarrUrl };

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("arr"), groupId));

    private static async Task<(HttpStatusCode Status, string Body)> DataAsync(HttpClient client, string path)
    {
        using var response = await client.GetHomepageDataAsync(new Uri(path, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public void The_widgets_are_registered_with_organizrs_keys()
    {
        var widgets = HomepageWidgets.Discover().All.ToDictionary(w => w.Type);

        Assert.Equal(("homepageSonarrEnabled", "homepage.sonarr"), (widgets["sonarr"].EnabledKey, widgets["sonarr"].SettingsSection));
        Assert.Equal(("homepageSonarrQueueEnabled", "homepage.sonarr", "queueRefreshMs"),
            (widgets["sonarrqueue"].EnabledKey, widgets["sonarrqueue"].SettingsSection, widgets["sonarrqueue"].Attribute.RefreshSetting));
        Assert.Equal("homepageRadarrQueueEnabled", widgets["radarrqueue"].EnabledKey);
        Assert.Equal(("homepageLidarrEnabled", "/admin/homepage/lidarr"), (widgets["lidarr"].EnabledKey, widgets["lidarr"].Attribute.SettingsPage));
        Assert.Equal("homepage.lidarr", widgets["lidarrqueue"].SettingsSection);
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order()
    {
        using var guest = _factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/sonarr/calendar")).AssertError(HttpStatusCode.Conflict, "homepageSonarrEnabled module is not enabled");
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/radarr/queue")).AssertError(HttpStatusCode.Conflict, "homepageRadarrQueueEnabled module is not enabled");
        Assert.Equal(HttpStatusCode.Conflict, (await DataAsync(guest, "/homepage/data/sonarrqueue")).Status);

        await SetUpAsync(ArrApp.Sonarr, url: string.Empty, groupId: GroupLevels.PowerUser);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await DataAsync(guest, "/homepage/data/sonarr")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await DataAsync(user, "/homepage/data/sonarr")).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/sonarr/queue")).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/sonarr/calendar")).AssertError(HttpStatusCode.UnprocessableEntity, "sonarrURL was not supplied");

        await SetUpAsync(ArrApp.Radarr, token: null);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/radarr/calendar")).AssertError(HttpStatusCode.UnprocessableEntity, "radarrToken was not supplied");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DataAsync(user, "/homepage/data/radarrqueue")).Status);
        Assert.Empty(_arr.Requests);

        // Organizr has no Lidarr queue route.
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/lidarr/queue")).AssertError(HttpStatusCode.NotFound, "Endpoint Not Found or Defined");
    }

    [Fact]
    public async Task The_calendar_asks_for_the_window_with_the_key_in_a_header_and_returns_events()
    {
        _arr.Calendar = new JsonArray(
            FakeArr.Episode(1, "Synthetic Show", 2, 3, "The Third", Now.AddDays(2), hasFile: true),
            FakeArr.Episode(2, "Old Show", 1, 1, "Long ago", Now.AddDays(-30)),
            FakeArr.Episode(3, "Future Show", 1, 1, "Far away", Now.AddDays(30)),
            new JsonObject { ["id"] = 4, ["series"] = "not an object" });
        await SetUpAsync(ArrApp.Sonarr, change: s => s.Unmonitored = true);
        using var user = await UserAsync();
        using var response = await user.GetAsync(new Uri("/api/v2/homepage/sonarr/calendar", UriKind.Relative), Cancel);
        var result = await CompatCalls.GetAsync(user, "/api/v2/homepage/sonarr/calendar");

        result.AssertSuccess(null);
        Assert.Contains("private", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        var request = Assert.Single(_arr.Requests);
        Assert.StartsWith("GET sonarr.test/api/v3/calendar?start=", request, StringComparison.Ordinal);
        Assert.Contains("&unmonitored=true&includeSeries=true key=yes", request, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeArr.ApiKey, request, StringComparison.Ordinal);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://x/" + request.Split(' ')[1].Split('/', 2)[1]).Query);
        var (start, end) = (DateTimeOffset.Parse(query["start"]!, System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse(query["end"]!, System.Globalization.CultureInfo.InvariantCulture));
        // Today, 14 days either way, and a day more on each side for apps that keep release days at midnight UTC.
        Assert.InRange((end - start).TotalDays, 30.9, 31.1);
        Assert.InRange((Now - start).TotalDays, 14, 16.1);

        var events = result.Data.EnumerateArray().ToList();
        var show = Assert.Single(events);
        Assert.Equal("sonarr", show.GetProperty("source").GetString());
        Assert.Equal("episode", show.GetProperty("kind").GetString());
        Assert.Equal("sonarr-0-1", show.GetProperty("id").GetString());
        Assert.Equal("Synthetic Show", show.GetProperty("title").GetString());
        Assert.Equal("S02E03 · The Third", show.GetProperty("subtitle").GetString());
        Assert.False(show.GetProperty("allDay").GetBoolean());
        Assert.EndsWith("Z", show.GetProperty("start").GetString(), StringComparison.Ordinal);
        Assert.True(show.GetProperty("hasFile").GetBoolean());
        Assert.DoesNotContain(FakeArr.ApiKey, result.Data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Radarr_shows_the_chosen_release_types_and_lidarr_its_albums()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _arr.Calendar = new JsonArray(FakeArr.Movie(7, "Synthetic Movie", 2026, cinema: today.AddDays(1), digital: today.AddDays(2), physical: today.AddDays(3)));
        await SetUpAsync(ArrApp.Radarr, change: s => (s.CinemaRelease, s.DigitalRelease, s.PhysicalRelease) = (true, false, true));
        using var user = await UserAsync();

        var movies = (await CompatCalls.GetAsync(user, "/api/v2/homepage/radarr/calendar")).Data.EnumerateArray().ToList();

        Assert.Equal(["cinema", "physical"], movies.Select(m => m.GetProperty("releaseType").GetString()));
        Assert.Equal("Synthetic Movie (2026)", movies[0].GetProperty("title").GetString());
        Assert.Equal("In cinemas", movies[0].GetProperty("subtitle").GetString());
        Assert.Equal(today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), movies[0].GetProperty("start").GetString());
        Assert.True(movies[0].GetProperty("allDay").GetBoolean());
        Assert.Contains(_arr.Requests, r => r.StartsWith("GET radarr.test/api/v3/calendar?", StringComparison.Ordinal) && r.Contains("&unmonitored=false key=yes", StringComparison.Ordinal));

        _arr.Calendar = new JsonArray(FakeArr.Album(9, "Synthetic Band", "First Album", today.AddDays(4), percentOfTracks: 100));
        await SetUpAsync(ArrApp.Lidarr);
        var album = Assert.Single((await CompatCalls.GetAsync(user, "/api/v2/homepage/lidarr/calendar")).Data.EnumerateArray());

        Assert.Equal(("lidarr", "album", "Synthetic Band", "First Album", true),
            (album.GetProperty("source").GetString(), album.GetProperty("kind").GetString(), album.GetProperty("title").GetString(),
             album.GetProperty("subtitle").GetString(), album.GetProperty("hasFile").GetBoolean()));
        var lidarr = Assert.Single(_arr.Requests, r => r.Contains("lidarr.test", StringComparison.Ordinal));
        Assert.StartsWith("GET lidarr.test/api/v1/calendar?", lidarr, StringComparison.Ordinal);
        Assert.DoesNotContain("unmonitored", lidarr, StringComparison.Ordinal);
        Assert.Contains("includeArtist=true", lidarr, StringComparison.Ordinal);
    }

    [Fact]
    public void The_upcoming_card_lists_today_and_later_by_day()
    {
        var zone = TimeZoneInfo.Utc;
        var window = CalendarWindow.For(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero), zone, 14, 3);
        CalendarEvent Timed(string id, string at, bool hasFile = false) => new("sonarr", "episode", id, "Show " + id, "S01E01", at, false, hasFile, true, null);
        var events = new List<CalendarEvent>
        {
            Timed("yesterday", "2026-12-17T20:00:00Z"),
            Timed("tonight", "2026-12-18T20:30:00Z", hasFile: true),
            new("radarr", "movie", "m", "Movie", "In cinemas", "2026-12-19", true, false, false, "cinema"),
            Timed("later", "2026-12-21T08:00:00Z"),
        };

        var card = JsonSerializer.SerializeToElement(ArrCards.Calendar(ArrApp.Sonarr, window, new ArrResult<CalendarEvent>([ArrOutcome.Ok], events)), JsonSerializerOptions.Web);

        var days = card.GetProperty("days").EnumerateArray().ToList();
        Assert.Equal(["Today", "Tomorrow", "Mon 21 Dec"], days.Select(d => d.GetProperty("label").GetString()));
        var tonight = Assert.Single(days[0].GetProperty("events").EnumerateArray());
        Assert.Equal(("Show tonight", "20:30", true), (tonight.GetProperty("title").GetString(), tonight.GetProperty("time").GetString(), tonight.GetProperty("downloaded").GetBoolean()));
        var movie = Assert.Single(days[1].GetProperty("events").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, movie.GetProperty("time").ValueKind);
        Assert.True(movie.GetProperty("unmonitored").GetBoolean());
        Assert.False(card.GetProperty("empty").GetBoolean());
        Assert.Equal("No episodes in the next 3 days.", card.GetProperty("emptyText").GetString());
        Assert.Equal(JsonValueKind.Null, card.GetProperty("problem").ValueKind);
    }

    [Fact]
    public async Task The_queue_card_and_route_show_progress_without_paths_hashes_or_keys()
    {
        _arr.Queue = new JsonObject
        {
            ["page"] = 1,
            ["totalRecords"] = 3,
            ["records"] = new JsonArray(
                FakeArr.Download(1, "Synthetic Show", 1, 2, "downloading", 1_000_000_000, 250_000_000, "02:03:04"),
                FakeArr.Download(2, "Other Show", 3, 4, "completed", 500, 0, null, trackedState: "importPending"),
                FakeArr.Download(3, "Broken Show", 1, 1, "warning", 500, 100, null, trackedStatus: "warning")),
        };
        await SetUpAsync(ArrApp.Sonarr);
        using var user = await UserAsync();

        var (status, body) = await DataAsync(user, "/homepage/data/sonarrqueue");
        var result = await CompatCalls.GetAsync(user, "/api/v2/homepage/sonarr/queue");

        Assert.Equal(HttpStatusCode.OK, status);
        var card = JsonElement.Parse(body);
        Assert.Equal("Sonarr queue", card.GetProperty("title").GetString());
        var items = card.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(("Synthetic Show", "S01E02 · Pilot", "Downloading", 75.0, "75%", "2h 3m", "954 MiB"),
            (items[0].GetProperty("name").GetString(), items[0].GetProperty("detail").GetString(), items[0].GetProperty("state").GetString(),
             items[0].GetProperty("percent").GetDouble(), items[0].GetProperty("percentText").GetString(), items[0].GetProperty("eta").GetString(),
             items[0].GetProperty("size").GetString()));
        Assert.Equal("Waiting to import", items[1].GetProperty("state").GetString());
        Assert.True(items[2].GetProperty("warning").GetBoolean());

        result.AssertSuccess(null);
        var content = result.Data.GetProperty("content");
        Assert.False(content.GetProperty("historyItems").GetBoolean());
        var first = content.GetProperty("queueItems")[0];
        Assert.Equal(("sonarr-0-1", "downloading", 1_000_000_000L, 250_000_000L, "02:03:04"),
            (first.GetProperty("id").GetString(), first.GetProperty("status").GetString(), first.GetProperty("size").GetInt64(),
             first.GetProperty("sizeLeft").GetInt64(), first.GetProperty("timeLeft").GetString()));
        Assert.Contains(_arr.Requests, r => r.StartsWith("GET sonarr.test/api/v3/queue?page=1&pageSize=200&includeSeries=true&includeEpisode=true key=yes", StringComparison.Ordinal));
        foreach (var text in new[] { body, result.Data.GetRawText() })
        {
            Assert.DoesNotContain("secret-folder", text, StringComparison.Ordinal);
            Assert.DoesNotContain("SYNTHETICHASH", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Synthetic indexer", text, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeArr.ApiKey, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Several_servers_are_merged_and_failures_are_reported_without_their_text()
    {
        _arr.Keys["sonarr2.test"] = "secondsynthetickey";
        _arr.Queue = new JsonArray(FakeArr.Download(1, "Synthetic Show", 1, 1, "downloading", 10, 5, "00:01:00"));
        _arr.DownHosts.Add("sonarr2.test");
        await SetUpAsync(ArrApp.Sonarr, url: $"{FakeArr.SonarrUrl}, http://sonarr2.test:8989", token: $"{FakeArr.ApiKey},secondsynthetickey");
        using var user = await UserAsync();

        var (status, body) = await DataAsync(user, "/homepage/data/sonarrqueue");

        Assert.Equal(HttpStatusCode.OK, status);
        var card = JsonElement.Parse(body);
        Assert.Equal("1 of 2 Sonarr servers couldn't be read.", card.GetProperty("problem").GetString());
        Assert.Equal("Synthetic Show", Assert.Single(card.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        Assert.Contains(_arr.Requests, r => r.StartsWith("GET sonarr2.test/api/v3/queue", StringComparison.Ordinal));

        _arr.DownHosts.Add("sonarr.test");
        await SetUpAsync(ArrApp.Radarr, url: "http://sonarr.test:7878");
        Assert.Equal(HttpStatusCode.BadGateway, (await DataAsync(user, "/homepage/data/radarrqueue")).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/radarr/calendar")).AssertError(HttpStatusCode.InternalServerError, "Radarr connection error - Check URL");
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains(FakeArr.ApiKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_key_is_said_on_the_card_and_answers_409()
    {
        await SetUpAsync(ArrApp.Sonarr, token: "wrongsynthetickey");
        using var user = await UserAsync();

        var (status, body) = await DataAsync(user, "/homepage/data/sonarr");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Sonarr didn't accept the API key.", JsonElement.Parse(body).GetProperty("problem").GetString());
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/sonarr/queue")).AssertError(HttpStatusCode.Conflict, "Sonarr response error - Check API key");
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("""{"records": 5}""")]
    [InlineData("""{"page": 1}""")]
    [InlineData("")]
    public async Task Unreadable_answers_are_a_bad_gateway_not_a_crash(string raw)
    {
        _arr.RawBody = raw;
        await SetUpAsync(ArrApp.Sonarr);
        using var user = await UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await DataAsync(user, "/homepage/data/sonarr")).Status);
        Assert.Equal(HttpStatusCode.BadGateway, (await DataAsync(user, "/homepage/data/sonarrqueue")).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/sonarr/calendar")).AssertError(HttpStatusCode.InternalServerError, "Sonarr response error - Check URL");
    }

    [Fact]
    public async Task Odd_values_inside_a_list_are_skipped()
    {
        _arr.Queue = JsonNode.Parse("""[1, "x", null, {"id": "7"}, {"id": 8, "size": 1e400, "sizeleft": -5, "series": [], "episode": {"seasonNumber": "x"}, "status": 3}]""")!;
        await SetUpAsync(ArrApp.Sonarr);
        using var user = await UserAsync();

        var (status, body) = await DataAsync(user, "/homepage/data/sonarrqueue");

        Assert.Equal(HttpStatusCode.OK, status);
        var item = Assert.Single(JsonElement.Parse(body).GetProperty("items").EnumerateArray());
        Assert.Equal(("Unknown", "Unknown", 0.0), (item.GetProperty("name").GetString(), item.GetProperty("state").GetString(), item.GetProperty("percent").GetDouble()));
    }

    [Fact]
    public async Task A_stalled_or_oversized_body_ends_the_read()
    {
        _arr.Stall = true;
        await SetUpAsync(ArrApp.Sonarr);
        using var user = await UserAsync();
        var timer = Stopwatch.StartNew();

        Assert.Equal(HttpStatusCode.BadGateway, (await DataAsync(user, "/homepage/data/sonarr")).Status);
        Assert.InRange(timer.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));

        _arr.Stall = false;
        _arr.Huge = true;
        Assert.Equal(HttpStatusCode.BadGateway, (await DataAsync(user, "/homepage/data/sonarrqueue")).Status);
    }

    [Fact]
    public async Task Viewers_share_one_read()
    {
        await SetUpAsync(ArrApp.Sonarr);
        using var user = await UserAsync();
        using var other = await UserAsync();

        Assert.Equal(HttpStatusCode.OK, (await DataAsync(user, "/homepage/data/sonarr")).Status);
        Assert.Equal(HttpStatusCode.OK, (await DataAsync(other, "/homepage/data/sonarr")).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/sonarr/calendar")).AssertSuccess(null);

        Assert.Equal(1, _arr.Count("/calendar"));
    }

    [Fact]
    public async Task The_compat_routes_refuse_cross_site_browser_requests()
    {
        await SetUpAsync(ArrApp.Sonarr);
        using var user = await UserAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/homepage/sonarr/queue", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        (await CompatCalls.SendAsync(user, request)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/homepage/sonarr/queue");
        Assert.Empty(_arr.Requests);
    }

    [Fact]
    public async Task The_test_route_is_for_co_admins_and_answers_like_plexs()
    {
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/sonarr", new { })).AssertError(HttpStatusCode.UnprocessableEntity, ArrCompat.NotSetUp);

        await SetUpAsync(ArrApp.Sonarr, calendar: false);
        (await CompatCalls.PostAsync(user, "/api/v2/test/sonarr", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/sonarr", new { })).AssertSuccess(ArrCompat.TestSucceeded);
        Assert.Contains("GET sonarr.test/api/v3/rootfolder key=yes", _arr.Requests);

        _arr.Keys["sonarr.test"] = "rotatedsynthetickey";
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/sonarr", new { })).AssertError(HttpStatusCode.UnprocessableEntity, ArrCompat.NotSetUpCorrectly);
        _arr.DownHosts.Add("sonarr.test");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/sonarr", new { })).AssertError(HttpStatusCode.InternalServerError, "Sonarr connection error");
    }

    [Fact]
    public async Task Saving_keeps_the_stored_key_only_for_the_same_servers()
    {
        await SetUpAsync(ArrApp.Radarr, change: s => s.QueueRefreshMs = 15_000);
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        ArrForm Form(string? url = FakeArr.RadarrUrl + "/", string? token = SecretStore.Masked, bool disableCertCheck = false, int pastDays = 7) =>
            new(url, token, disableCertCheck, false, true, true, true, false, pastDays, 21);

        Assert.Null(await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(), Cancel));
        Assert.Equal(ArrAdmin.ReenterToken, (await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(url: "http://elsewhere.test"), Cancel))?.Message);
        Assert.Equal(ArrAdmin.ReenterToken, (await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(url: $"{FakeArr.RadarrUrl},http://second.test"), Cancel))?.Message);
        Assert.Equal(ArrAdmin.ReenterToken, (await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(disableCertCheck: true), Cancel))?.Message);
        Assert.Equal(ArrAdmin.ReenterToken, (await ArrAdmin.TestAsync(scope.ServiceProvider, ArrApp.Radarr, Form(url: "http://elsewhere.test"), Cancel)).Message);
        Assert.NotNull(await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(url: "ftp://radarr.test"), Cancel));
        Assert.NotNull(await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(url: "http://a.test,http://b.test", token: "onlyone"), Cancel));
        Assert.NotNull(await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(token: "has space"), Cancel));
        Assert.NotNull(await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(pastDays: 400), Cancel));
        Assert.Empty(_arr.Requests);

        Assert.Null(await ArrAdmin.SaveAsync(ArrApp.Radarr, settings, secrets, Form(url: "http://a.test, http://b.test", token: "keya, keyb"), Cancel));
        var saved = await settings.GetAsync<ArrSettings>(ArrApp.Radarr.Section, Cancel);
        Assert.Equal(("http://a.test,http://b.test", true, true, true, false, 15_000),
            (saved.Url, saved.Unmonitored, saved.CinemaRelease, saved.DigitalRelease, saved.PhysicalRelease, saved.QueueRefreshMs));
        Assert.Equal("keya,keyb", await secrets.GetAsync(ArrApp.Radarr.TokenSecret, Cancel));
        var window = await settings.GetAsync<CalendarWindowSettings>(CalendarWindowSettings.Section, Cancel);
        Assert.Equal((7, 21), (window.PastDays, window.FutureDays));
    }

    [Fact]
    public async Task The_admin_test_uses_the_form_and_the_stored_key()
    {
        await SetUpAsync(ArrApp.Lidarr);
        await using var scope = _factory.Services.CreateAsyncScope();
        ArrForm Form(string? token) => new(FakeArr.LidarrUrl, token, false, false, false, false, false, true, 14, 14);

        Assert.Equal((true, "Connected to Lidarr."), await ArrAdmin.TestAsync(scope.ServiceProvider, ArrApp.Lidarr, Form(SecretStore.Masked), Cancel));
        Assert.Equal((false, "Lidarr didn't accept the API key."), await ArrAdmin.TestAsync(scope.ServiceProvider, ArrApp.Lidarr, Form("wrongsynthetickey"), Cancel));
        Assert.Contains("GET lidarr.test/api/v1/rootfolder key=yes", _arr.Requests);
    }

    [Fact]
    public async Task The_settings_pages_are_for_co_admins_and_never_show_the_key()
    {
        await SetUpAsync(ArrApp.Sonarr);
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();

        foreach (var app in ArrApp.All)
        {
            var (status, page) = await DataAsync(coAdmin, app.SettingsPage);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("API key", page, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeArr.ApiKey, page, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Forbidden, (await DataAsync(user, app.SettingsPage)).Status);
            Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == app.SettingsPage).Group);
        }
    }

    [Fact]
    public async Task The_homepage_renders_both_cards()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        await SetUpAsync(ArrApp.Sonarr);
        using var user = await UserAsync();

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("data-hp-widget=\"sonarr\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"sonarrqueue\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-list=\"days\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeArr.ApiKey, page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_config_api_carries_the_keys_and_binds_the_key_to_the_url()
    {
        using var admin = await UserAsync(GroupLevels.Admin);

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new
        {
            sonarrURL = FakeArr.SonarrUrl,
            sonarrToken = FakeArr.ApiKey,
            sonarrUnmonitored = "true",
            homepageSonarrEnabled = true,
            homepageSonarrAuth = "4",
            homepageSonarrQueueEnabled = true,
            homepageOrderSonarrQueue = "12",
            calendarEnd = "30",
        })).AssertSuccess("Config items updated");
        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;

        Assert.Equal(FakeArr.SonarrUrl, config.GetProperty("sonarrURL").GetString());
        Assert.Equal(SecretStore.Masked, config.GetProperty("sonarrToken").GetString());
        Assert.True(config.GetProperty("sonarrUnmonitored").GetBoolean());
        Assert.Equal(30, config.GetProperty("calendarEnd").GetInt32());
        Assert.Equal(14, config.GetProperty("calendarStart").GetInt32());
        Assert.True(config.GetProperty("radarrPhysicalRelease").GetBoolean());
        Assert.Equal(60000, config.GetProperty("homepageRadarrQueueRefresh").GetInt32());
        Assert.False(config.TryGetProperty("homepageOrdersonarr", out _));
        var rows = await _factory.QueryAsync(db => db.HomepageItems.AsNoTracking().ToDictionaryAsync(i => i.Type, Cancel));
        Assert.Equal((true, 4, 14), (rows["sonarr"].Enabled, rows["sonarr"].RequiredGroupId, rows["sonarr"].Order));
        Assert.Equal((true, 12), (rows["sonarrqueue"].Enabled, rows["sonarrqueue"].Order));
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            Assert.Equal(FakeArr.ApiKey, await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync("homepage.sonarr.token", Cancel));
        }

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { sonarrURL = "http://elsewhere.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send sonarrToken again: with these changes it would go to another address or with a weaker certificate check.");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { sonarrURL = FakeArr.SonarrUrl + "/" })).AssertSuccess("Config items updated");
    }

    [Fact]
    public void The_settings_classes_default_to_organizrs_defaults()
    {
        var typed = new Dictionary<string, JsonObject>
        {
            ["homepage.sonarr"] = JsonSerializer.SerializeToNode(new ArrSettings(), JsonSerializerOptions.Web)!.AsObject(),
            ["homepage.radarr"] = JsonSerializer.SerializeToNode(new ArrSettings(), JsonSerializerOptions.Web)!.AsObject(),
            ["homepage.lidarr"] = JsonSerializer.SerializeToNode(new ArrSettings(), JsonSerializerOptions.Web)!.AsObject(),
            [CalendarWindowSettings.Section] = JsonSerializer.SerializeToNode(new CalendarWindowSettings(), JsonSerializerOptions.Web)!.AsObject(),
        };

        foreach (var rule in HomePort.Import.SettingsMap.Settings.Where(r => typed.ContainsKey(r.Section)))
        {
            var expected = HomePort.Import.SettingsMap.ToSetting(rule, rule.Default, out _);
            Assert.True(typed[rule.Section].ContainsKey(rule.Property), rule.Key);
            Assert.Equal(expected.ToJsonString(), typed[rule.Section][rule.Property]!.ToJsonString());
        }
    }
}
