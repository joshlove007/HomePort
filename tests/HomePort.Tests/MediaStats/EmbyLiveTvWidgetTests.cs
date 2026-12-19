using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Emby;
using HomePort.Integrations.EmbyLiveTv;
using HomePort.Tests.Monitors;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.EmbyLiveTv;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.MediaStats;

/// <summary>The Emby Live TV card and its compat routes, against a fake Emby, with the Emby widget's connection.</summary>
public sealed class EmbyLiveTvWidgetTests : IDisposable
{
    private const string ApiKey = "synthetic-emby-key";
    private const string Type = EmbyLiveTvWidget.TypeId;

    private readonly MonitorTestApp _app = new(EmbyLiveTvFeed.ClientName, TimeSpan.FromMinutes(2));
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public EmbyLiveTvWidgetTests()
    {
        _app.Upstream.Respond = request =>
        {
            if (!request.Headers.TryGetValues("X-Emby-Token", out var keys) || keys.Single() != ApiKey)
            {
                return FakeUpstream.Status(HttpStatusCode.Unauthorized);
            }

            return request.RequestUri!.AbsolutePath switch
            {
                "/emby/LiveTv/Info" => FakeUpstream.Json("""{"IsEnabled": true, "Services": [{"Name": "Tuner", "Status": "Ok"}], "EnabledUsers": []}"""),
                "/emby/LiveTv/Recordings" => FakeUpstream.Json(List(
                    new { Name = "Evening News", ChannelName = "Channel 5", StartDate = At(-0.5), EndDate = At(0.5), Status = "InProgress", Path = "/recordings/news.ts" },
                    new { Name = "Nature Hour", EpisodeTitle = "Rivers", ChannelName = "Channel 9", StartDate = At(-25), EndDate = At(-24), Status = "Completed", IsSeries = true, Path = "/recordings/nature.ts" })),
                "/emby/LiveTv/Timers" => FakeUpstream.Json(List(
                    new { Name = "Quiz Night", ChannelName = "Channel 3", StartDate = At(2), EndDate = At(3), Status = "New", SeriesTimerId = "st1", ProgramInfo = new { EpisodeTitle = "Round One" } },
                    new { Name = "Far Future", ChannelName = "Channel 3", StartDate = At(24 * 20), EndDate = At(24 * 20 + 1), Status = "New", SeriesTimerId = (string?)null, ProgramInfo = new { EpisodeTitle = "Later" } },
                    new { Name = "Dropped", ChannelName = "Channel 1", StartDate = At(1), EndDate = At(2), Status = "Cancelled", SeriesTimerId = (string?)null, ProgramInfo = new { EpisodeTitle = "No" } })),
                "/emby/LiveTv/SeriesTimers" => FakeUpstream.Json("""{"Items": [{"Name": "Quiz Night", "RecordAnyChannel": false}], "TotalRecordCount": 1}"""),
                _ => FakeUpstream.Status(HttpStatusCode.NotFound),
            };
        };
    }

    public void Dispose() => _app.Dispose();

    private string At(double hours) => _now.AddHours(hours).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string List(params object[] items) => JsonSerializer.Serialize(new { Items = items, TotalRecordCount = items.Length });

    private async Task SetUpAsync(EmbyLiveTvSettings? settings = null, string url = "http://emby.test:8096/emby", string? key = ApiKey, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(EmbySettings.Section, new EmbySettings { Url = url });
        await _app.SaveAsync(EmbyLiveTvSettings.Section, settings ?? new EmbyLiveTvSettings());
        if (key is not null)
        {
            await _app.SetSecretAsync(EmbySettings.ApiKeySecret, key);
        }
    }

    [Fact]
    public async Task The_routes_run_the_gate_with_the_emby_connection_without_calling_emby()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/embyLiveTVTracker/stats")).AssertError(HttpStatusCode.Conflict, "homepageEmbyLiveTVTrackerEnabled module is not enabled");

        await SetUpAsync(url: string.Empty, key: null, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/embyLiveTVTracker/activity")).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/embyLiveTVTracker/activity")).AssertError(HttpStatusCode.UnprocessableEntity, "embyURL was not supplied");
        await _app.SaveAsync(EmbySettings.Section, new EmbySettings { Url = "http://emby.test:8096/emby" });
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/embyLiveTVTracker/stats")).AssertError(HttpStatusCode.UnprocessableEntity, "embyToken was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_shows_whats_recording_scheduled_and_finished_without_the_key_or_paths()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("1 recording · 1 scheduled · 1 series", data.GetProperty("summary").GetString());
        Assert.Equal("Evening News", Assert.Single(data.GetProperty("recording").EnumerateArray()).GetProperty("name").GetString());
        var next = Assert.Single(data.GetProperty("scheduled").EnumerateArray());
        Assert.Equal(("Quiz Night", "Round One", true), (next.GetProperty("name").GetString(), next.GetProperty("detail").GetString(), next.GetProperty("series").GetBoolean()));
        Assert.StartsWith("Channel 3 · ", next.GetProperty("meta").GetString(), StringComparison.Ordinal);
        Assert.EndsWith(" · 1h", next.GetProperty("meta").GetString(), StringComparison.Ordinal);
        Assert.Equal("Nature Hour", Assert.Single(data.GetProperty("completed").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(["/emby/LiveTv/Info", "/emby/LiveTv/Recordings", "/emby/LiveTv/SeriesTimers", "/emby/LiveTv/Timers"],
            _app.Upstream.Requests.Select(r => r.RequestUri!.AbsolutePath).Order());
        Assert.DoesNotContain(ApiKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain("/recordings/", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compact_view_and_the_display_options_trim_the_card()
    {
        await SetUpAsync(new EmbyLiveTvSettings { CompactView = true, ShowCompleted = false, ShowSeriesInfo = false, DaysShown = 30 });
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, Type)).Body);

        var scheduled = data.GetProperty("scheduled").EnumerateArray().ToList();
        Assert.Equal(["Quiz Night", "Far Future"], scheduled.Select(s => s.GetProperty("name").GetString()));
        Assert.All(scheduled, s => Assert.Equal(JsonValueKind.Null, s.GetProperty("meta").ValueKind));
        Assert.All(scheduled, s => Assert.Equal(JsonValueKind.Null, s.GetProperty("detail").ValueKind));
        Assert.False(data.GetProperty("showCompleted").GetBoolean());
        Assert.True(data.GetProperty("compact").GetBoolean());
    }

    [Fact]
    public async Task The_compat_routes_return_counts_and_lists_and_share_one_read()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var stats = await CompatCalls.GetAsync(user, "/api/v2/homepage/embyLiveTVTracker/stats");
        var activity = await CompatCalls.GetAsync(user, "/api/v2/homepage/embyLiveTVTracker/activity");

        stats.AssertSuccess(null);
        Assert.Equal((true, 1, 1, 1, 1), (stats.Data.GetProperty("liveTvEnabled").GetBoolean(), stats.Data.GetProperty("recording").GetInt32(),
            stats.Data.GetProperty("scheduled").GetInt32(), stats.Data.GetProperty("seriesRecordings").GetInt32(), stats.Data.GetProperty("completed").GetInt32()));
        activity.AssertSuccess(null);
        var quiz = activity.Data.GetProperty("scheduled")[0];
        Assert.Equal(("Quiz Night", "Round One", "Channel 3", true), (quiz.GetProperty("name").GetString(), quiz.GetProperty("episodeTitle").GetString(),
            quiz.GetProperty("channel").GetString(), quiz.GetProperty("series").GetBoolean()));
        Assert.EndsWith("Z", quiz.GetProperty("start").GetString(), StringComparison.Ordinal);
        Assert.Equal(4, _app.Upstream.Requests.Count);
    }

    [Fact]
    public async Task A_refused_key_is_a_credentials_failure_and_an_unreachable_emby_a_bad_gateway()
    {
        await SetUpAsync(key: "synthetic-wrong-key");
        using var user = await _app.UserAsync();

        var refused = JsonElement.Parse((await MonitorTestApp.CardAsync(user, Type)).Body);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/embyLiveTVTracker/stats")).AssertError(HttpStatusCode.Conflict, "Emby response error - Check API key");

        Assert.Equal(HomepageCardFailure.Credentials, refused.GetProperty("failure").GetString());
        await _app.SetSecretAsync(EmbySettings.ApiKeySecret, ApiKey);
        _app.Upstream.Down = true;
        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        _app.AssertNotLogged(ApiKey, "synthetic-wrong-key");
    }

    [Fact]
    public async Task A_stalled_body_ends_the_read()
    {
        _app.RequestTimeout = TimeSpan.FromSeconds(1);
        _app.Upstream.StallBody = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        Assert.True(_app.Upstream.StalledReadsCancelled > 0);
    }

    [Fact]
    public async Task The_test_route_is_for_co_admins()
    {
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        using var user = await _app.UserAsync();
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/embyLiveTVTracker", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "URL and/or Token not setup");

        await SetUpAsync();
        (await CompatCalls.PostAsync(user, "/api/v2/test/embyLiveTVTracker", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/embyLiveTVTracker", new { })).AssertSuccess("API Connection succeeded");
    }

    [Fact]
    public void Recordings_that_failed_or_were_cancelled_never_count_as_recorded()
    {
        LiveTvEntry Ended(string name, string? status) => new(name, null, "Channel 1", _now.AddHours(-3), _now.AddHours(-2), status, false);
        var reading = new LiveTvReading(HomePort.Web.Homepage.UpstreamOutcome.Ok, true,
            [Ended("Done", "Completed"), Ended("Broke", "Error"), Ended("Stopped", "Aborted"), Ended("Dropped", "Cancelled"),
             Ended("No status", null), Ended("Stale", "InProgress")],
            // A timer Emby still calls in progress after its end isn't recording now either.
            [Ended("Stale timer", "InProgress")], 0);

        var activity = EmbyLiveTvCard.Sort(reading, new EmbyLiveTvSettings(), _now);
        var stats = JsonSerializer.SerializeToElement(EmbyLiveTvCard.Stats(reading, new EmbyLiveTvSettings(), _now));

        Assert.Equal(["Done", "No status", "Stale"], activity.Completed.Select(e => e.Name).Order());
        Assert.Empty(activity.Recording);
        Assert.Equal((3, 0), (stats.GetProperty("completed").GetInt32(), stats.GetProperty("recording").GetInt32()));
    }

    [Fact]
    public async Task Saving_checks_the_ranges_and_keeps_the_refresh_interval()
    {
        await SetUpAsync(new EmbyLiveTvSettings { RefreshMs = 120_000 });
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var co = await _app.Factory.AddUserAsync(CompatCalls.Unique("co"), GroupLevels.CoAdmin);
        var caller = new HomePort.Web.Auth.CurrentUser(co.Id, co.Username, GroupLevels.CoAdmin, null);

        Assert.NotNull(await EmbyLiveTvAdmin.SaveAsync(scope.ServiceProvider, caller, new EmbyLiveTvSettings { DaysShown = 0 }, Cancel));
        Assert.NotNull(await EmbyLiveTvAdmin.SaveAsync(scope.ServiceProvider, caller, new EmbyLiveTvSettings { MaxItems = 500 }, Cancel));
        Assert.Null(await EmbyLiveTvAdmin.SaveAsync(scope.ServiceProvider, caller, new EmbyLiveTvSettings { DaysShown = 3, RefreshMs = 5 }, Cancel));

        var saved = await _app.SettingsAsync<EmbyLiveTvSettings>(EmbyLiveTvSettings.Section);
        Assert.Equal((3, 120_000), (saved.DaysShown, saved.RefreshMs));
    }
}
