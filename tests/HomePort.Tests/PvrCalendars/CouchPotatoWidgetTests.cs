using System.Globalization;
using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.CouchPotato;
using HomePort.Web.Homepage.Widgets.Upcoming;
using HomePort.Tests.Monitors;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.PvrCalendars;

/// <summary>The CouchPotato card, its compat route, its calendar feed and its settings page, against a fake CouchPotato.</summary>
public sealed class CouchPotatoWidgetTests : IDisposable
{
    private const string ApiKey = "0123456789abcdef0123456789abcdef";
    private const string Url = "http://couchpotato.test:5050/cp";
    private const string CompatPath = "/api/v2/homepage/couchpotato/calendar";

    private readonly MonitorTestApp _app = new("couchpotato", TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).DateTime);

    public CouchPotatoWidgetTests()
    {
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath switch
        {
            "/cp/api/" + ApiKey + "/media.list" => FakeUpstream.Json(Wanted()),
            "/cp/api/" + ApiKey + "/app.available" => FakeUpstream.Json("""{"success": true}"""),
            var path when path.StartsWith("/cp/api/", StringComparison.Ordinal) => FakeUpstream.Json("""{"success": false, "error": "Wrong API key used"}"""),
            _ => FakeUpstream.Status(HttpStatusCode.NotFound),
        };
    }

    public void Dispose() => _app.Dispose();

    private static readonly string[] MadeUpTitles = ["Made Up Movie"];

    private static long Unix(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();

    // CouchPotato's media.list answer for made-up movies: one in cinemas in two days, one out on disc in five (already
    // downloaded), one past the window, one without dates.
    private static string Wanted() => JsonSerializer.Serialize(new
    {
        success = true,
        empty = false,
        total = 4,
        movies = new object[]
        {
            new { _id = "m1", status = "active", title = "Synthetic Voyage", info = new { year = 2026, release_date = new { theater = Unix(Today.AddDays(2)), dvd = Unix(Today.AddDays(200)) } }, releases = Array.Empty<object>() },
            new { _id = "m2", status = "active", info = new { titles = MadeUpTitles, year = 2025, release_date = new { theater = 0, dvd = Unix(Today.AddDays(5)) } }, releases = new[] { new { status = "done" } } },
            new { _id = "m3", status = "active", title = "Far Away", info = new { release_date = new { theater = Unix(Today.AddDays(300)) } } },
            new { _id = "m4", status = "active", title = "No Dates", info = new { year = 2027 } },
        },
    });

    private async Task SetUpAsync(string url = Url, string? token = ApiKey, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync("couchpotato", groupId: groupId);
        await _app.SaveAsync("homepage.couchpotato", new ServerListSettings { Url = url });
        if (token is not null)
        {
            await _app.SetSecretAsync("homepage.couchpotato.token", token);
        }
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_couchpotato()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageCouchpotatoEnabled module is not enabled");

        await SetUpAsync(url: string.Empty, token: null, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await MonitorTestApp.CardAsync(guest, "couchpotato")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, "couchpotato")).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "couchpotatoURL was not supplied");

        await _app.SaveAsync("homepage.couchpotato", new ServerListSettings { Url = Url });
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "couchpotatoToken was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_shows_wanted_movies_on_their_release_days_without_the_key()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, "couchpotato");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("CouchPotato", data.GetProperty("title").GetString());
        var events = data.GetProperty("days").EnumerateArray().SelectMany(d => d.GetProperty("events").EnumerateArray()).ToList();
        Assert.Equal(["Synthetic Voyage (2026)", "Made Up Movie (2025)"], events.Select(e => e.GetProperty("title").GetString()));
        Assert.Equal(["In cinemas", "Physical release"], events.Select(e => e.GetProperty("subtitle").GetString()));
        Assert.Equal([false, true], events.Select(e => e.GetProperty("downloaded").GetBoolean()));
        Assert.Equal("/cp/api/" + ApiKey + "/media.list?type=movie&status=active", Assert.Single(_app.Upstream.Paths));
        Assert.DoesNotContain(ApiKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain("couchpotato.test", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_compat_route_returns_calendar_events_and_shares_one_read()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, CompatPath);
        await MonitorTestApp.CardAsync(user, "couchpotato");

        result.AssertSuccess(null);
        var events = result.Data.EnumerateArray().ToList();
        Assert.Equal(2, events.Count);
        var first = events[0];
        Assert.Equal(("couchpotato", "movie", "couchpotato-0-m1-cinema", true, "cinema"),
            (first.GetProperty("source").GetString(), first.GetProperty("kind").GetString(), first.GetProperty("id").GetString(),
             first.GetProperty("allDay").GetBoolean(), first.GetProperty("releaseType").GetString()));
        Assert.Equal(Today.AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), first.GetProperty("start").GetString());
        Assert.Single(_app.Upstream.Requests);
        Assert.DoesNotContain(ApiKey, result.Data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_key_is_a_credentials_failure_and_409()
    {
        await SetUpAsync(token: "fedcba9876543210fedcba9876543210");
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, "couchpotato");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, "CouchPotato response error - Check API key");
    }

    [Fact]
    public async Task An_unreachable_app_is_a_bad_gateway_without_leaking_the_key()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, "couchpotato");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, "CouchPotato connection error - Check URL");
        _app.AssertNotLogged(ApiKey);
    }

    [Fact]
    public async Task A_stalled_body_ends_the_read()
    {
        _app.RequestTimeout = TimeSpan.FromSeconds(1);
        _app.Upstream.StallBody = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, "couchpotato")).Status);
        Assert.True(_app.Upstream.StalledReadsCancelled > 0);
    }

    [Fact]
    public async Task Two_servers_pair_with_their_keys_and_a_missing_key_sends_nothing()
    {
        await SetUpAsync(url: $"{Url},http://second.test/cp", token: ApiKey + ",");
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, "couchpotato")).Body);

        Assert.Equal("1 of 2 CouchPotato servers couldn't be read.", data.GetProperty("problem").GetString());
        Assert.Single(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_calendar_feed_reads_through_the_cards_own_gate()
    {
        await SetUpAsync(groupId: GroupLevels.PowerUser);
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var feed = Assert.Single(services.GetServices<CalendarFeed>(), f => f.Type == "couchpotato");
        var widget = services.GetRequiredService<HomepageWidgets>().Find(feed.Type)!;
        var http = new DefaultHttpContext { RequestServices = services };

        var (_, denied) = await HomepageGate.CheckAsync(http, widget, GroupLevels.User);
        var (context, failure) = await HomepageGate.CheckAsync(http, widget, GroupLevels.PowerUser);
        var result = await feed.ReadAsync(context!);

        Assert.Equal(StatusCodes.Status401Unauthorized, denied?.Status);
        Assert.Null(failure);
        Assert.Equal("CouchPotato", feed.Label);
        Assert.Equal(["couchpotato-0-m1-cinema", "couchpotato-0-m2-physical"], result.Items.Select(e => e.Id));
    }

    [Fact]
    public async Task Saving_keeps_the_key_only_for_the_same_servers_and_only_admins_save_or_test()
    {
        await SetUpAsync();
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var app = CouchPotatoApp.Instance;

        Assert.Equal(KeyedAppAdmin.OnlyAdmins, (await SaveAsync(coAdmin, new("http://evil.test", "aa", false, false)))?.Message);
        Assert.Equal(KeyedAppAdmin.ReenterToken, (await SaveAsync(admin, new("http://elsewhere.test", SecretStore.Masked, false, false)))?.Message);
        Assert.Equal(KeyedAppAdmin.ReenterToken, (await SaveAsync(admin, new(Url, " ***Secure*** ", true, false)))?.Message);
        Assert.Equal((false, KeyedAppAdmin.OnlyAdmins), await KeyedAppAdmin.TestAsync(services, coAdmin, app, new(Url, SecretStore.Masked, false, false), Cancel));
        Assert.Equal((false, KeyedAppAdmin.ReenterToken), await KeyedAppAdmin.TestAsync(services, admin, app, new("http://elsewhere.test", SecretStore.Masked, false, false), Cancel));
        Assert.Empty(_app.Upstream.Requests);

        Assert.Equal((true, "Connected to CouchPotato."), await KeyedAppAdmin.TestAsync(services, admin, app, new(Url + "/", SecretStore.Masked, false, false), Cancel));
        Assert.Equal((false, "CouchPotato didn't accept the API key."),
            await KeyedAppAdmin.TestAsync(services, admin, app, new(Url, "ffffffffffffffffffffffffffffffff", false, false), Cancel));
        Assert.NotNull(await SaveAsync(admin, new(Url, "has spaces", false, false)));
        Assert.NotNull(await SaveAsync(admin, new($"{Url},http://b.test", "abc", false, false)));
        Assert.Null(await SaveAsync(admin, new("http://elsewhere.test", "abcdef", false, true)));
        Assert.Equal("abcdef", await _app.SecretAsync("homepage.couchpotato.token"));
        var saved = await _app.SettingsAsync<ServerListSettings>("homepage.couchpotato");
        Assert.Equal(("http://elsewhere.test", true), (saved.Url, saved.UseCustomCertificate));
        Assert.Equal("CouchPotato settings and API key", Assert.Single(await _app.Factory.AuditAsync("homepage.update")).Detail);
    }

    [Fact]
    public async Task The_settings_page_never_shows_the_key()
    {
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var page = await admin.GetStringAsync(new Uri("/admin/homepage/couchpotato", UriKind.Relative), Cancel);

        Assert.Contains("CouchPotato", page, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_config_api_binds_the_keys_to_the_urls()
    {
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { couchpotatoURL = Url, couchpotatoToken = ApiKey, homepageCouchpotatoEnabled = true }))
            .AssertSuccess("Config items updated");
        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;

        Assert.Equal(SecretStore.Masked, config.GetProperty("couchpotatoToken").GetString());
        Assert.Equal(Url, config.GetProperty("couchpotatoURL").GetString());
        var row = await _app.Factory.QueryAsync(db => db.HomepageItems.AsNoTracking().SingleAsync(i => i.Type == "couchpotato", Cancel));
        Assert.Equal((true, 14), (row.Enabled, row.Order));
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { couchpotatoURL = "http://elsewhere.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send couchpotatoToken again: with these changes it would go to another address or with a weaker certificate check.");
    }

    /// <summary>A save as the settings page makes it: one transaction, the caller re-read first.</summary>
    private Task<HomePort.Web.Admin.AdminError?> SaveAsync(CurrentUser caller, KeyedAppForm form) =>
        HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(_app.Factory.Services.GetRequiredService<IServiceScopeFactory>(), caller,
            _app.Factory.Services.GetRequiredService<TimeProvider>(), (services, current) => KeyedAppAdmin.SaveAsync(services, current, CouchPotatoApp.Instance, form, Cancel));

    private async Task<CurrentUser> CallerAsync(int groupId)
    {
        var user = await _app.Factory.AddUserAsync(CompatCalls.Unique("cpadmin"), groupId);
        (await _app.Factory.SignedInClientAsync(user)).Dispose();
        var session = await _app.Factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }
}
