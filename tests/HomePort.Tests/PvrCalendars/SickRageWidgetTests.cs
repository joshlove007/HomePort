using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Tests.Monitors;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Upcoming;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.PvrCalendars;

/// <summary>The SickRage / SickChill card, its compat and test routes, against a fake SickChill.</summary>
public sealed class SickRageWidgetTests : IDisposable
{
    private const string ApiKey = "abcdefabcdefabcdefabcdefabcdef12";
    private const string Url = "http://sickchill.test:8081";
    private const string CompatPath = "/api/v2/homepage/sickrage/calendar";

    private readonly MonitorTestApp _app = new("sickrage", TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).DateTime);

    public SickRageWidgetTests()
    {
        _app.Upstream.Respond = request =>
        {
            var query = request.RequestUri!.Query;
            if (request.RequestUri.AbsolutePath != $"/api/{ApiKey}/")
            {
                return FakeUpstream.Json("""{"result": "denied", "message": "Wrong API key", "data": {}}""");
            }

            return query.Contains("cmd=future", StringComparison.Ordinal) ? FakeUpstream.Json(Future())
                : query.Contains("cmd=sb.ping", StringComparison.Ordinal) ? FakeUpstream.Json("""{"result": "success", "message": "Pong", "data": {"pid": 1}}""")
                : FakeUpstream.Status(HttpStatusCode.NotFound);
        };
    }

    public void Dispose() => _app.Dispose();

    // SickChill's future answer for made-up shows, one episode in each group SickChill uses.
    private static string Future() => JsonSerializer.Serialize(new
    {
        result = "success",
        message = string.Empty,
        data = new
        {
            missed = new[] { Episode("Past Show", -2, 1, 4, "Gone By") },
            today = new[] { Episode("Synthetic Show", 0, 2, 1, "Premiere") },
            soon = new[] { Episode("Made Up Series", 3, 1, 10, "Finale") },
            later = new[] { Episode("Far Show", 60, 1, 1, "Much Later") },
        },
    });

    private static object Episode(string show, int days, int season, int episode, string name) => new
    {
        airdate = Today.AddDays(days).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        airs = "Monday 9:00 PM",
        show_name = show,
        season,
        episode,
        ep_name = name,
        indexerid = 1000 + days,
        quality = "HD",
        paused = 0,
    };

    private async Task SetUpAsync(string? token = ApiKey)
    {
        await _app.AddItemAsync("sickrage");
        await _app.SaveAsync("homepage.sickrage", new ServerListSettings { Url = Url });
        if (token is not null)
        {
            await _app.SetSecretAsync("homepage.sickrage.token", token);
        }
    }

    [Fact]
    public async Task The_card_lists_coming_episodes_and_the_compat_route_all_of_the_window()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, "sickrage")).Body);
        var result = await CompatCalls.GetAsync(user, CompatPath);

        var events = data.GetProperty("days").EnumerateArray().SelectMany(d => d.GetProperty("events").EnumerateArray()).ToList();
        Assert.Equal(["Synthetic Show", "Made Up Series"], events.Select(e => e.GetProperty("title").GetString()));
        Assert.Equal("S01E10 · Finale", events[1].GetProperty("subtitle").GetString());
        Assert.Equal("Today", data.GetProperty("days")[0].GetProperty("label").GetString());
        result.AssertSuccess(null);
        Assert.Equal(["sickrage-0-998-1x4", "sickrage-0-1000-2x1", "sickrage-0-1003-1x10"], result.Data.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        Assert.Contains("cmd=future", Assert.Single(_app.Upstream.Paths), StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, result.Data.GetRawText() + data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_denied_key_is_a_credentials_failure()
    {
        await SetUpAsync("00000000000000000000000000000000");
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, "sickrage")).Body);

        Assert.Equal(HomepageCardFailure.Credentials, data.GetProperty("failure").GetString());
        Assert.Equal("SickRage didn't accept the API key.", data.GetProperty("problem").GetString());
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, "SickRage response error - Check API key");
    }

    [Fact]
    public async Task An_answer_that_isnt_sickchills_is_a_bad_gateway()
    {
        _app.Upstream.Respond = _ => FakeUpstream.Text("<html>login</html>", "text/html");
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, "sickrage")).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, "SickRage response error - Check URL");
    }

    [Fact]
    public async Task The_test_route_is_for_co_admins_and_pings_every_server()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        (await CompatCalls.PostAsync(user, "/api/v2/test/sickrage", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/sickrage", new { })).AssertSuccess("API Connection succeeded");
        _app.Upstream.Down = true;
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/sickrage", new { })).AssertError(HttpStatusCode.InternalServerError, "SickRage connection error");
        Assert.Contains(_app.Upstream.Paths, path => path.Contains("cmd=sb.ping", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Couchpotato_has_no_test_route_and_both_feed_the_calendar()
    {
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        await using var scope = _app.Factory.Services.CreateAsyncScope();

        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/couchpotato", new { })).AssertError(HttpStatusCode.NotFound, "Endpoint Not Found or Defined");
        Assert.Equal(["couchpotato", "sickrage", "trakt"], scope.ServiceProvider.GetServices<CalendarFeed>().Select(f => f.Type).Order());
    }
}
