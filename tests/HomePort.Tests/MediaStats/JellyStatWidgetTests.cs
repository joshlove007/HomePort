using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.JellyStat;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.JellyStat;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.MediaStats;

/// <summary>The JellyStat card, its compat routes and its settings rules, against a fake JellyStat.</summary>
public sealed class JellyStatWidgetTests : IDisposable
{
    private const string ApiKey = "synthetic-jellystat-key";
    private const string Type = JellyStatWidget.TypeId;
    private const string PublicUrl = "https://stats.example.test";
    private const string InternalUrl = "http://jellystat.test:3000";
    private const string ItemId = "0123456789abcdef0123456789abcdef";

    private readonly MonitorTestApp _app = new(JellyStatFeed.ClientName, TimeSpan.FromMinutes(2));
    private readonly List<(string Path, string Body)> _calls = [];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public JellyStatWidgetTests() => _app.Upstream.Respond = Respond;

    public void Dispose() => _app.Dispose();

    /// <summary>JellyStat as its Swagger document and its routes describe it, for made-up libraries and people.</summary>
    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var body = request.Content is { } content ? new StreamReader(content.ReadAsStream()).ReadToEnd() : string.Empty;
        lock (_calls)
        {
            _calls.Add((request.RequestUri!.PathAndQuery, body));
        }

        if (request.RequestUri!.Host != "jellystat.test" || !request.Headers.TryGetValues("x-api-token", out var keys) || keys.Single() != ApiKey)
        {
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message": "Invalid API key"}""") };
        }

        var type = body.Length > 0 && JsonElement.Parse(body).TryGetProperty("type", out var value) ? value.GetString() : null;
        return request.RequestUri.AbsolutePath switch
        {
            "/stats/getLibraryOverview" => FakeUpstream.Json("""
                [{"Id": "l1", "Name": "Movies", "CollectionType": "movies", "Library_Count": "1204", "Season_Count": "0", "Episode_Count": "0"},
                 {"Id": "l2", "Name": "Shows", "CollectionType": "tvshows", "Library_Count": 312, "Season_Count": 900, "Episode_Count": "9876"}]
                """),
            "/stats/getMostActiveUsers" => FakeUpstream.Json("""[{"Plays": "42", "UserId": "u1", "Name": "alice"}, {"Plays": "1", "UserId": "u2", "Name": "bob"}]"""),
            "/stats/getMostViewedByType" => FakeUpstream.Json(type switch
            {
                "Movie" => """[{"Plays": "7", "total_playback_duration": "25200", "Name": "Synthetic Film", "Id": "m1", "PrimaryImageHash": "h", "archived": false}]""",
                "Series" => """[{"Plays": 12, "total_playback_duration": 40000, "Name": "Made Up Show", "Id": "s1", "PrimaryImageHash": null, "archived": false}]""",
                _ => "[]",
            }),
            "/api/getHistory" => FakeUpstream.Json($$"""
                {"current_page": 1, "pages": 1, "size": 10, "results": [
                  {"FullName": "Made Up Show : S1E2 - Pilot", "UserName": "bob", "Client": "Web", "DeviceName": "Firefox",
                   "RemoteEndPoint": "192.0.2.44", "ActivityDateInserted": "{{DateTimeOffset.UtcNow.AddHours(-1):O}}", "PlaybackDuration": 2520}]}
                """),
            "/api/getItemDetails" => FakeUpstream.Json("""
                [{"Id": "0123456789abcdef0123456789abcdef", "Name": "Synthetic Film", "Type": "Movie", "ProductionYear": 2026, "LibraryName": "Movies",
                  "Path": "/media/movies/private-path.mkv", "times_played": "7", "total_play_time": "25200"}]
                """),
            _ => FakeUpstream.Status(HttpStatusCode.NotFound),
        };
    }

    private async Task SetUpAsync(JellyStatSettings? settings = null, string? key = ApiKey, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(JellyStatSettings.Section, settings ?? new JellyStatSettings { Url = PublicUrl, InternalUrl = InternalUrl });
        if (key is not null)
        {
            await _app.SetSecretAsync(JellyStatSettings.ApiKeySecret, key);
        }
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_and_the_frame_needs_no_key()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/jellystat")).AssertError(HttpStatusCode.Conflict, "homepageJellyStatEnabled module is not enabled");

        await SetUpAsync(new JellyStatSettings(), key: null, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);
        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/jellystat")).AssertError(HttpStatusCode.UnprocessableEntity, "jellyStatURL was not supplied");
        await _app.SaveAsync(JellyStatSettings.Section, new JellyStatSettings { Url = PublicUrl });
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/jellystat")).AssertError(HttpStatusCode.UnprocessableEntity, "jellyStatApikey was not supplied");

        await _app.SaveAsync(JellyStatSettings.Section, new JellyStatSettings { Url = PublicUrl, DisplayMode = "iframe", IframeHeight = 640, IframeScrolling = false });
        var frame = JsonElement.Parse((await MonitorTestApp.CardAsync(power, Type)).Body);

        Assert.Equal((PublicUrl + "/", "640", "no"), (frame.GetProperty("iframe").GetString(), frame.GetProperty("height").GetString(), frame.GetProperty("scrolling").GetString()));
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_native_card_lists_libraries_people_titles_and_plays_without_the_key_or_addresses()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Last 30 days", data.GetProperty("period").GetString());
        Assert.Equal(["1,204 movies", "312 shows · 9,876 episodes"], data.GetProperty("libraries").EnumerateArray().Select(l => l.GetProperty("counts").GetString()));
        Assert.Equal(["42 plays", "1 play"], data.GetProperty("users").EnumerateArray().Select(u => u.GetProperty("plays").GetString()));
        Assert.Equal(["Most watched movies", "Most watched shows"], data.GetProperty("watched").EnumerateArray().Select(w => w.GetProperty("heading").GetString()));
        var play = Assert.Single(data.GetProperty("recent").EnumerateArray());
        Assert.Equal(("Made Up Show : S1E2 - Pilot", "bob · Web"), (play.GetProperty("title").GetString(), play.GetProperty("who").GetString()));
        Assert.Matches("^(Today|Yesterday) [0-9]{2}:[0-9]{2}$", play.GetProperty("when").GetString());
        Assert.Contains(_calls, c => c.Path == "/stats/getMostViewedByType" && c.Body.Contains("\"type\":\"Series\"", StringComparison.Ordinal) && c.Body.Contains("\"days\":30", StringComparison.Ordinal));
        Assert.Contains(_calls, c => c.Path == "/api/getHistory?size=10&page=1");
        Assert.Equal(6, _calls.Count);
        foreach (var secret in new[] { ApiKey, "192.0.2.44", "jellystat.test", "Firefox" })
        {
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Lists_that_are_switched_off_are_never_asked_for()
    {
        await SetUpAsync(new JellyStatSettings { Url = PublicUrl, InternalUrl = InternalUrl, ShowMostWatched = false, ShowUsers = false, ShowLibraries = false, Days = 7, MaxItems = 3 });
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, Type)).Body);

        Assert.Equal(["/api/getHistory?size=3&page=1"], _calls.Select(c => c.Path));
        Assert.Equal(0, data.GetProperty("users").GetArrayLength());
        Assert.Equal("Last 7 days", data.GetProperty("period").GetString());
    }

    [Fact]
    public async Task The_compat_route_returns_numbers_and_a_refused_key_is_a_credentials_failure()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, "/api/v2/homepage/jellystat");

        result.AssertSuccess(null);
        Assert.Equal(1204, result.Data.GetProperty("libraries")[0].GetProperty("items").GetInt64());
        Assert.Equal(7, result.Data.GetProperty("mostWatched").GetProperty("movies")[0].GetProperty("plays").GetInt64());
        Assert.Equal(2520, result.Data.GetProperty("recent")[0].GetProperty("seconds").GetInt64());
        Assert.DoesNotContain("192.0.2.44", result.Data.GetRawText(), StringComparison.Ordinal);

        await _app.SetSecretAsync(JellyStatSettings.ApiKeySecret, "synthetic-wrong-key");
        var refused = JsonElement.Parse((await MonitorTestApp.CardAsync(user, Type)).Body);
        Assert.Equal(HomepageCardFailure.Credentials, refused.GetProperty("failure").GetString());
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/jellystat")).AssertError(HttpStatusCode.Conflict, "JellyStat response error - Check API key");
    }

    [Fact]
    public async Task An_unreachable_jellystat_is_a_bad_gateway_without_leaking()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/jellystat")).AssertError(HttpStatusCode.InternalServerError, "JellyStat connection error - Check URL");
        _app.AssertNotLogged(ApiKey);
    }

    [Fact]
    public async Task Metadata_needs_an_item_id_and_never_returns_file_paths()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        (await CompatCalls.PostAsync(user, "/api/v2/homepage/jellystat/metadata", new { id = "../../etc" })).AssertError(HttpStatusCode.UnprocessableEntity, "id was not supplied");
        var result = await CompatCalls.PostAsync(user, "/api/v2/homepage/jellystat/metadata", new { id = ItemId });

        result.AssertSuccess(null);
        Assert.Equal(("Synthetic Film", "Movie", 2026, 7), (result.Data.GetProperty("name").GetString(), result.Data.GetProperty("type").GetString(),
            result.Data.GetProperty("year").GetInt32(), result.Data.GetProperty("plays").GetInt32()));
        Assert.DoesNotContain("private-path", result.Data.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(_calls, c => c.Path == "/api/getItemDetails" && c.Body == $$"""{"Id":"{{ItemId}}"}""");
    }

    [Fact]
    public async Task The_key_stays_with_both_addresses_and_co_admins_only_change_the_look()
    {
        await SetUpAsync();
        var admin = await _app.Factory.AddUserAsync(CompatCalls.Unique("jsadmin"), GroupLevels.Admin);
        var co = await _app.Factory.AddUserAsync(CompatCalls.Unique("jsco"), GroupLevels.CoAdmin);
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var asAdmin = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var asCo = new CurrentUser(co.Id, co.Username, GroupLevels.CoAdmin, null);
        JellyStatForm Form(Action<JellyStatSettings> change, string? key = SecretStore.Masked)
        {
            var settings = new JellyStatSettings { Url = PublicUrl, InternalUrl = InternalUrl };
            change(settings);
            return new JellyStatForm { Settings = settings, ApiKey = key };
        }

        Assert.Equal(JellyStatAdmin.ReenterApiKey, (await JellyStatAdmin.SaveAsync(services, asAdmin, Form(s => s.InternalUrl = "http://evil.test"), Cancel))?.Message);
        Assert.Equal(JellyStatAdmin.ReenterApiKey, (await JellyStatAdmin.SaveAsync(services, asAdmin, Form(s => s.InternalUrl = string.Empty), Cancel))?.Message);
        Assert.Equal((false, JellyStatAdmin.ReenterApiKey), await JellyStatAdmin.TestAsync(services, asAdmin, Form(s => s.Url = "http://evil.test"), Cancel));
        Assert.Null(await JellyStatAdmin.SaveAsync(services, asCo, Form(s => { s.InternalUrl = "http://evil.test"; s.Days = 90; }, "co-admin-key"), Cancel));
        Assert.Empty(_calls);

        var saved = await _app.SettingsAsync<JellyStatSettings>(JellyStatSettings.Section);
        Assert.Equal((InternalUrl, 90), (saved.InternalUrl, saved.Days));
        Assert.Equal(ApiKey, await _app.SecretAsync(JellyStatSettings.ApiKeySecret));
        Assert.Equal((true, "Connected to JellyStat."), await JellyStatAdmin.TestAsync(services, asAdmin, Form(_ => { }), Cancel));
    }

    [Fact]
    public async Task The_config_api_binds_the_key_to_the_internal_address_too()
    {
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { jellyStatURL = PublicUrl, jellyStatInternalURL = InternalUrl, jellyStatApikey = ApiKey, homepageJellyStatEnabled = true }))
            .AssertSuccess("Config items updated");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { jellyStatInternalURL = "http://evil.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send jellyStatApikey again: with these changes it would go to another address or with a weaker certificate check.");
        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;

        Assert.Equal(SecretStore.Masked, config.GetProperty("jellyStatApikey").GetString());
        Assert.Equal(InternalUrl, config.GetProperty("jellyStatInternalURL").GetString());
        Assert.Equal("native", config.GetProperty("homepageJellyStatDisplayMode").GetString());
        Assert.Equal(48, config.GetProperty("homepageOrderJellyStat").GetInt32());
    }
}
