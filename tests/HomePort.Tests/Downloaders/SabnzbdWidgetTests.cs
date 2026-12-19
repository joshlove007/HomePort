using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Sabnzbd;
using HomePort.Web.Homepage;

namespace HomePort.Tests.Downloaders;

public sealed class SabnzbdWidgetTests : IDisposable
{
    private const string QueuePath = "/api/v2/homepage/sabnzbd/queue";

    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static SabnzbdSettings Settings(Action<SabnzbdSettings>? change = null)
    {
        var settings = new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl };
        change?.Invoke(settings);
        return settings;
    }

    private Task SetUpAsync(SabnzbdSettings? settings = null, string? apiKey = FakeSabnzbd.ApiKey, bool enabled = true, int groupId = GroupLevels.User) =>
        _app.SetUpAsync("sabnzbd", settings ?? Settings(), SabnzbdSettings.ApiKeySecret, apiKey, enabled, groupId);

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_sabnzbd()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, QueuePath)).AssertError(HttpStatusCode.Conflict, "homepageSabnzbdEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), apiKey: null, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Equal(HttpStatusCode.Forbidden, (await DownloaderTestApp.DataAsync(user, "sabnzbd")).Status);
        (await CompatCalls.GetAsync(power, QueuePath)).AssertError(HttpStatusCode.UnprocessableEntity, "sabnzbdURL was not supplied");

        await _app.Factory.UpdateAsync(async db =>
        {
            db.Settings.Find("homepage.sabnzbd")!.Json = JsonSerializer.Serialize(Settings(), JsonSerializerOptions.Web);
            await db.SaveChangesAsync(DownloaderTestApp.Cancel);
        });
        (await CompatCalls.GetAsync(power, QueuePath)).AssertError(HttpStatusCode.UnprocessableEntity, "sabnzbdToken was not supplied");
        Assert.Empty(_app.Sabnzbd.Requests);
    }

    [Fact]
    public async Task The_card_shows_the_queue_and_history_without_secrets_and_buttons_only_for_co_admins()
    {
        await SetUpAsync(Settings(s => s.Combine = true));
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var (status, body) = await DownloaderTestApp.DataAsync(user, "sabnzbd");
        var admin = JsonElement.Parse((await DownloaderTestApp.DataAsync(coAdmin, "sabnzbd")).Body);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Downloaders", data.GetProperty("title").GetString());
        Assert.Equal("2.0 MiB/s", data.GetProperty("download").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("upload").ValueKind);
        Assert.Equal("3 jobs · 1 downloading", data.GetProperty("summary").GetString());
        var debian = data.GetProperty("items")[0];
        Assert.Equal(("Debian.netinst", "Downloading", 45.0, "2m", "1.0 GiB", "linux"),
            (debian.GetProperty("name").GetString(), debian.GetProperty("state").GetString(), debian.GetProperty("percent").GetDouble(),
             debian.GetProperty("eta").GetString(), debian.GetProperty("size").GetString(), debian.GetProperty("category").GetString()));
        var history = data.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(["Completed", "Failed"], history.Select(h => h.GetProperty("state").GetString()));
        Assert.True(history[1].GetProperty("failed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, history[0].GetProperty("category").ValueKind);
        Assert.False(data.GetProperty("canPause").GetBoolean());
        Assert.True(admin.GetProperty("canPause").GetBoolean());
        Assert.False(admin.GetProperty("canResume").GetBoolean());
        Assert.Contains($"GET /api history limit={SabnzbdClient.HistoryLimit}", _app.Sabnzbd.Requests);
        AssertNoSecrets(body);
        _app.AssertNotLogged(FakeSabnzbd.ApiKey);
    }

    [Fact]
    public async Task The_compat_queue_passes_on_only_safe_fields()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(QueuePath, UriKind.Relative));
        using var raw = await user.SendAsync(request, DownloaderTestApp.Cancel);

        var result = await CompatCalls.GetAsync(user, QueuePath);

        Assert.True(raw.Headers.CacheControl is { Private: true, NoCache: true });
        result.AssertSuccess(null);
        var content = result.Data.GetProperty("content");
        var queue = content.GetProperty("queueItems").EnumerateArray().ToList();
        Assert.Equal(["SABnzbd_nzo_Debian.netinst", "SABnzbd_nzo_Ubuntu.desktop", "SABnzbd_nzo_Fedora.workstation"], queue.Select(i => i.GetProperty("nzo_id").GetString()));
        Assert.False(queue[0].TryGetProperty("password", out _));
        Assert.False(queue[0].TryGetProperty("script", out _));
        var history = content.GetProperty("historyItems").EnumerateArray().ToList();
        Assert.Equal(2, history.Count);
        Assert.False(history[0].TryGetProperty("storage", out _));
        Assert.False(history[0].TryGetProperty("url", out _));
        AssertNoSecrets(result.Data.GetRawText());
    }

    [Fact]
    public async Task A_wrong_api_key_is_a_409_and_a_card_problem()
    {
        await SetUpAsync(apiKey: "wrong-synthetic-key");
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.Conflict, "SABnzbd response error - Check credentials");
        var (status, body) = await DownloaderTestApp.DataAsync(user, "sabnzbd");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("SABnzbd didn't accept the API key.", JsonElement.Parse(body).GetProperty("problem").GetString());
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
    }

    [Fact]
    public async Task Unreachable_or_unreadable_sabnzbd_gives_502_and_500_without_leaking()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        _app.Sabnzbd.Down = true;

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "sabnzbd")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "SABnzbd connection error - Check URL");
        _app.AssertNotLogged("leaky-detail");

        _app.Sabnzbd.Down = false;
        _app.Sabnzbd.RawAnswer = """{"queue":{"slots":[{"filename":"a","filename":"b"}]}}""";
        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "sabnzbd")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "SABnzbd response error - Check URL and credentials");
    }

    [Fact]
    public async Task Only_co_admins_pause_and_resume_through_the_compat_routes_and_it_is_audited()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        (await CompatCalls.PostAsync(user, "/api/v2/homepage/sabnzbd/queue/pause", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        using var crossSite = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/homepage/sabnzbd/queue/pause", UriKind.Relative));
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Unauthorized, (await CompatCalls.SendAsync(coAdmin, crossSite)).Status);
        Assert.False(_app.Sabnzbd.Paused);

        (await CompatCalls.PostAsync(coAdmin, "/api/v2/homepage/sabnzbd/queue/pause", new { })).AssertSuccess("SABnzbd queue paused");
        Assert.True(_app.Sabnzbd.Paused);
        Assert.True(JsonElement.Parse((await DownloaderTestApp.DataAsync(coAdmin, "sabnzbd")).Body).GetProperty("canResume").GetBoolean());
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/homepage/sabnzbd/queue/resume", new { })).AssertSuccess("SABnzbd queue resumed");
        Assert.False(_app.Sabnzbd.Paused);

        Assert.Single(await _app.Factory.AuditAsync("homepage.pause"));
        Assert.Single(await _app.Factory.AuditAsync("homepage.resume"));
    }

    [Fact]
    public async Task The_cards_buttons_need_the_header_the_same_origin_and_a_co_admin()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        Assert.Equal(HttpStatusCode.BadRequest, await ActAsync(coAdmin, "pause", header: false));
        Assert.Equal(HttpStatusCode.Forbidden, await ActAsync(coAdmin, "pause", fetchSite: "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await ActAsync(user, "pause"));
        Assert.Equal(HttpStatusCode.NotFound, await ActAsync(coAdmin, "delete"));
        Assert.False(_app.Sabnzbd.Paused);

        Assert.Equal(HttpStatusCode.OK, await ActAsync(coAdmin, "pause"));
        Assert.True(_app.Sabnzbd.Paused);
    }

    [Fact]
    public async Task Only_the_first_of_an_imported_url_and_key_list_is_used()
    {
        await SetUpAsync(Settings(s => s.Url = $"{FakeSabnzbd.BaseUrl}, http://second.test:8080"), apiKey: $"{FakeSabnzbd.ApiKey},other-synthetic-key");
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertSuccess(null);
    }

    [Theory]
    [InlineData("1:02:03:04", 93_784)]
    [InlineData("0:16:44", 1_004)]
    [InlineData("12:00", 720)]
    [InlineData("soon", 0)]
    [InlineData("1:-2:00", 0)]
    public void Time_left_is_read_as_seconds(string text, long seconds) => Assert.Equal(seconds, SabnzbdClient.Seconds(text));

    private static async Task<HttpStatusCode> ActAsync(HttpClient client, string action, bool header = true, string? fetchSite = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/homepage/sabnzbd/queue/{action}", UriKind.Relative));
        if (header)
        {
            request.Headers.Add(HomePort.Web.Homepage.HomepageEndpoints.RequestHeader, "1");
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        using var response = await client.SendAsync(request, DownloaderTestApp.Cancel);
        return response.StatusCode;
    }

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(FakeSabnzbd.ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSabnzbd.ArchivePassword, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSabnzbd.IndexerKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("/downloads", text, StringComparison.Ordinal);
    }
}
