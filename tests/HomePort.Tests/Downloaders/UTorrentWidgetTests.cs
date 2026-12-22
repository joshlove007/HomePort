using System.Net;
using System.Text.Json;
using HomePort.Integrations.UTorrent;
using HomePort.Web.Homepage;

namespace HomePort.Tests.Downloaders;

public sealed class UTorrentWidgetTests : IDisposable
{
    private const string QueuePath = "/api/v2/homepage/utorrent/queue";

    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static UTorrentSettings Settings(Action<UTorrentSettings>? change = null)
    {
        var settings = new UTorrentSettings { Url = FakeUTorrent.BaseUrl, Username = FakeUTorrent.Username };
        change?.Invoke(settings);
        return settings;
    }

    private Task SetUpAsync(UTorrentSettings? settings = null, string? password = FakeUTorrent.Password) =>
        _app.SetUpAsync("utorrent", settings ?? Settings(), UTorrentSettings.PasswordSecret, password);

    [Fact]
    public async Task The_card_and_compat_route_list_torrents_with_one_token_and_without_secrets()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await DownloaderTestApp.DataAsync(user, "utorrent");
        var compat = await CompatCalls.GetAsync(user, QueuePath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("5 torrents · 1 downloading · 1 seeding", data.GetProperty("summary").GetString());
        var items = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Downloading", "Seeding", "Finished", "Paused", "Error"], items.Select(i => i.GetProperty("state").GetString()));
        Assert.Equal((45.6, "linux", "0.50"), (items[0].GetProperty("percent").GetDouble(), items[0].GetProperty("category").GetString(), items[0].GetProperty("ratio").GetString()));
        Assert.Equal(JsonValueKind.String, items[0].GetProperty("eta").ValueKind);
        Assert.True(items[4].GetProperty("error").GetBoolean());
        compat.AssertSuccess(null);
        var torrent = compat.Data.GetProperty("content").GetProperty("queueItems")[0];
        Assert.Equal(("AAA111", 201, "Debian netinst", 456), (torrent.GetProperty("Hash").GetString(), torrent.GetProperty("TorrentStatus").GetInt32(),
            torrent.GetProperty("Name").GetString(), torrent.GetProperty("Progress").GetInt32()));
        // Organizr's names for the speeds, eta, label and message, and the status and percentage it derives.
        Assert.Equal((0L, 1_048_576L, 7_380L, "linux", "Downloading 45.6 %", "Downloading", "45.6 %"),
            (torrent.GetProperty("upSpeed").GetInt64(), torrent.GetProperty("downSpeed").GetInt64(), torrent.GetProperty("eta").GetInt64(),
             torrent.GetProperty("Labels").GetString(), torrent.GetProperty("Message").GetString(), torrent.GetProperty("Status").GetString(),
             torrent.GetProperty("Percent").GetString()));
        var failed = compat.Data.GetProperty("content").GetProperty("queueItems")[4];
        Assert.Equal(("Error: disk full", "90.0 %"), (failed.GetProperty("Status").GetString(), failed.GetProperty("Percent").GetString()));
        // One token for both calls, sent with its cookie.
        Assert.Equal(1, _app.UTorrent.TokenRequests);
        Assert.Equal(3, _app.UTorrent.Requests.Count);
        foreach (var text in new[] { body, compat.Data.GetRawText() })
        {
            Assert.DoesNotContain("synthetic-passkey", text, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-rss-key", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/downloads", text, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-token", text, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeUTorrent.Password, text, StringComparison.Ordinal);
        }

        _app.AssertNotLogged(FakeUTorrent.Password);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_stale_token_is_fetched_again_once(HttpStatusCode stale)
    {
        await SetUpAsync();
        _app.UTorrent.StaleStatus = stale;
        using var user = await _app.UserAsync();
        Assert.Equal(HttpStatusCode.OK, (await DownloaderTestApp.DataAsync(user, "utorrent")).Status);

        _app.UTorrent.RotateToken();
        var (status, body) = await DownloaderTestApp.DataAsync(user, "utorrent");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(JsonElement.Parse(body).GetProperty("ok").GetBoolean());
        Assert.Equal(2, _app.UTorrent.TokenRequests);
        Assert.Equal(5, _app.UTorrent.Requests.Count);
    }

    [Fact]
    public async Task A_fresh_token_turned_down_once_is_fetched_again_without_a_credentials_pause()
    {
        await SetUpAsync();
        _app.UTorrent.RefuseFirstList = true;
        using var user = await _app.UserAsync();

        var (status, body) = await DownloaderTestApp.DataAsync(user, "utorrent");
        (await CompatCalls.GetAsync(user, QueuePath)).AssertSuccess(null);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(JsonElement.Parse(body).GetProperty("ok").GetBoolean());
        // token, list (401), token, list; then the remembered token.
        Assert.Equal(2, _app.UTorrent.TokenRequests);
        Assert.Equal(5, _app.UTorrent.Requests.Count);
    }

    [Fact]
    public async Task Large_counters_keep_every_digit_and_numbers_out_of_range_are_dropped()
    {
        await SetUpAsync();
        _app.UTorrent.RawAnswer = """{"torrents":[["AAA111",201,"Big",9007199254740993,1000,0,0,1e400,0,0,0,"",0,0,0,0,0,0,0]]}""";
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, QueuePath);

        result.AssertSuccess(null);
        var torrent = result.Data.GetProperty("content").GetProperty("queueItems")[0];
        Assert.Equal("9007199254740993", torrent.GetProperty("Size").GetRawText());
        Assert.Equal(JsonValueKind.Null, torrent.GetProperty("Ratio").ValueKind);
    }

    [Fact]
    public async Task A_remembered_token_turned_down_uses_the_one_retry()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        Assert.Equal(HttpStatusCode.OK, (await DownloaderTestApp.DataAsync(user, "utorrent")).Status);

        _app.UTorrent.StaleTokens = true;
        var (status, _) = await DownloaderTestApp.DataAsync(user, "utorrent");

        // The remembered token's list (400), then one fresh token and its list (400 again): no third list.
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal(2, _app.UTorrent.TokenRequests);
        Assert.Equal(5, _app.UTorrent.Requests.Count);
    }

    [Fact]
    public async Task A_refused_token_page_is_a_credentials_failure_without_waiting_for_its_body()
    {
        await SetUpAsync(password: "wrong-synthetic");
        _app.UTorrent.RefusedTokenPage = new StreamContent(new Calendar.FakeCalendarServers.StallingStream());
        using var user = await _app.UserAsync();

        var card = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "utorrent")).Body);

        Assert.Equal(HomepageCardFailure.Credentials, card.GetProperty("failure").GetString());
    }

    [Fact]
    public async Task Refused_credentials_are_a_credentials_failure_and_not_retried_at_once()
    {
        await SetUpAsync(password: "wrong-synthetic");
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.Conflict, "uTorrent response error - Check credentials");
        var card = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "utorrent")).Body);

        Assert.Equal(HomepageCardFailure.Credentials, card.GetProperty("failure").GetString());
        Assert.Equal("uTorrent didn't accept the username and password.", card.GetProperty("problem").GetString());
        Assert.Equal(["GET /gui/token.html"], _app.UTorrent.Requests);
    }

    [Fact]
    public async Task The_hide_switches_apply_and_a_url_ending_in_gui_works()
    {
        await SetUpAsync(Settings(s => { s.Url = FakeUTorrent.BaseUrl + "/gui/"; s.HideSeeding = true; s.HideCompleted = true; }));
        using var user = await _app.UserAsync();

        var items = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "utorrent")).Body).GetProperty("items").EnumerateArray();

        Assert.Equal(["Debian netinst", "Alpine minirootfs", "Gentoo stage3"], items.Select(i => i.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Unreachable_or_unreadable_utorrent_gives_502_and_500_without_leaking()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        _app.UTorrent.Down = true;

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "utorrent")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "uTorrent connection error - Check URL");
        _app.AssertNotLogged("leaky-detail");

        _app.UTorrent.Down = false;
        _app.UTorrent.RawAnswer = """{"torrents":{"not":"a list"}}""";
        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "utorrent")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "uTorrent response error - Check URL and credentials");

        _app.UTorrent.RawAnswer = """{"torrents":[["AAA111",201,"bad \uDC00 surrogate"]]}""";
        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "utorrent")).Status);
    }
}
