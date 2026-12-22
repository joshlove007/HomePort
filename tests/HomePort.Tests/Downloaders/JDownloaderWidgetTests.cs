using System.Net;
using System.Text.Json;
using HomePort.Integrations.JDownloader;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Downloaders;
using HomePort.Web.Homepage.Widgets.JDownloader;

namespace HomePort.Tests.Downloaders;

public sealed class JDownloaderWidgetTests : IDisposable
{
    private const string QueuePath = "/api/v2/homepage/jdownloader/queue";

    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private Task SetUpAsync(string? password = FakeJDownloader.Password, string username = FakeJDownloader.Username) =>
        _app.SetUpAsync("jdownloader", new JDownloaderSettings { Url = FakeJDownloader.BaseUrl, Username = username }, JDownloaderSettings.PasswordSecret, password);

    [Fact]
    public async Task The_card_and_compat_route_list_packages_without_links_paths_or_keys()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await DownloaderTestApp.DataAsync(user, "jdownloader");
        var compat = await CompatCalls.GetAsync(user, QueuePath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal(("JDownloader", "2.0 MiB/s", "5 packages · 1 downloading"),
            (data.GetProperty("title").GetString(), data.GetProperty("download").GetString(), data.GetProperty("summary").GetString()));
        var items = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Debian netinst", "Ubuntu desktop", "Fedora workstation", "Arch iso", "Gentoo stage3"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(["Downloading", "Finished", "Waiting", "In LinkGrabber", "Failed"], items.Select(i => i.GetProperty("state").GetString()));
        var debian = items[0];
        Assert.Equal((50.0, "1.5 GiB", "6m"), (debian.GetProperty("percent").GetDouble(), debian.GetProperty("size").GetString(), debian.GetProperty("eta").GetString()));
        Assert.True(items[4].GetProperty("error").GetBoolean());
        compat.AssertSuccess(null);
        // Downloads in queueItems, the LinkGrabber's packages in their own arrays.
        var content = compat.Data.GetProperty("content");
        string?[] Names(string list) => [.. content.GetProperty(list).EnumerateArray().Select(p => p.GetProperty("name").GetString())];
        Assert.Equal(["Debian netinst", "Ubuntu desktop", "Fedora workstation"], Names("queueItems"));
        Assert.Equal(["Arch iso"], Names("grabberItems"));
        Assert.Equal(["Gentoo stage3"], Names("encryptedItems"));
        Assert.Empty(Names("offlineItems"));
        Assert.False(content.GetProperty("historyItems").GetBoolean());
        // The bridge's state, LinkGrabber collecting and update ready, in that order.
        Assert.Equal("""["RUNNING",true,false]""", content.GetProperty("$status").GetRawText());
        var package = content.GetProperty("queueItems")[0];
        Assert.Equal(("Debian netinst", "1.5 GB", 50, "1700000000123"), (package.GetProperty("name").GetString(),
            package.GetProperty("size").GetString(), package.GetProperty("percentage").GetInt32(), package.GetProperty("uuid").GetRawText()));
        foreach (var field in new[] { "path", "urls", "url", "filenames", "linkids", "list" })
        {
            Assert.False(package.TryGetProperty(field, out _), field);
        }

        foreach (var text in new[] { body, compat.Data.GetRawText() })
        {
            Assert.DoesNotContain(FakeJDownloader.PremiumKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain("/downloads", text, StringComparison.Ordinal);
            Assert.DoesNotContain(".part1.rar", text, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeJDownloader.Password, text, StringComparison.Ordinal);
        }

        _app.AssertNotLogged(FakeJDownloader.Password);
    }

    [Fact]
    public async Task A_paused_jdownloader_shows_the_queue_paused()
    {
        await SetUpAsync();
        _app.JDownloader.State = "PAUSE";
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "jdownloader")).Body);

        Assert.True(data.GetProperty("paused").GetBoolean());
        Assert.Equal("Paused", data.GetProperty("items")[0].GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("items")[0].GetProperty("down").ValueKind);
    }

    [Fact]
    public async Task A_refused_bridge_login_is_a_credentials_failure()
    {
        await SetUpAsync(password: "wrong-synthetic");
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.Conflict, "JDownloader response error - Check credentials");
        var card = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "jdownloader")).Body);

        Assert.Equal(HomepageCardFailure.Credentials, card.GetProperty("failure").GetString());
        Assert.Single(_app.JDownloader.Requests);
    }

    [Fact]
    public async Task A_bridge_without_a_login_is_called_without_one()
    {
        _app.JDownloader.RequireLogin = false;
        await SetUpAsync(password: null, username: string.Empty);
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertSuccess(null);
    }

    [Theory]
    [InlineData("/api/myjd")]
    [InlineData("/api/myjd/")]
    public async Task The_bridge_is_asked_at_its_address_as_typed(string path)
    {
        _app.JDownloader.Path = path;
        await _app.SetUpAsync("jdownloader", new JDownloaderSettings { Url = FakeJDownloader.BaseUrl + path, Username = FakeJDownloader.Username },
            JDownloaderSettings.PasswordSecret, FakeJDownloader.Password);
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertSuccess(null);

        Assert.Equal([$"GET {path}"], _app.JDownloader.Requests);
    }

    [Fact]
    public void Adding_or_dropping_the_trailing_slash_needs_the_password_again()
    {
        var saved = new JDownloaderSettings { Url = FakeJDownloader.BaseUrl + "/api/myjd" };

        Assert.False(DownloaderAdmin.MayKeepSecret(saved, new JDownloaderSettings { Url = FakeJDownloader.BaseUrl + "/api/myjd/" }));
        Assert.True(DownloaderAdmin.MayKeepSecret(saved, new JDownloaderSettings { Url = " " + FakeJDownloader.BaseUrl + "/api/myjd " }));
        Assert.True(DownloaderAdmin.MayKeepSecret(new JDownloaderSettings { Url = FakeJDownloader.BaseUrl }, new JDownloaderSettings { Url = FakeJDownloader.BaseUrl + "/" }));
    }

    [Fact]
    public void A_bridge_url_the_card_couldnt_call_isnt_saved()
    {
        var spaced = DownloaderAdmin.Validate(JDownloaderWidget.App, new JDownloaderSettings { Url = FakeJDownloader.BaseUrl + "/api/ myjd" });

        Assert.Equal("The JDownloader URL must be one http or https address.", spaced?.Message);
        Assert.Null(DownloaderAdmin.Validate(JDownloaderWidget.App, new JDownloaderSettings { Url = FakeJDownloader.BaseUrl + "/api/myjd" }));
    }

    [Fact]
    public async Task A_bridge_that_cant_reach_my_jdownloader_or_cant_be_reached_is_a_502()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        _app.JDownloader.Status = HttpStatusCode.BadRequest;

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "jdownloader")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "JDownloader response error - Check URL and credentials");

        _app.JDownloader.Status = null;
        _app.JDownloader.Down = true;
        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "jdownloader")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "JDownloader connection error - Check URL");
        _app.AssertNotLogged("leaky-detail");
    }

    [Theory]
    [InlineData("<html>not json</html>")]
    [InlineData("""{"packages":false}""")]
    [InlineData("""{"packages":{"downloader":[{"name":"a","name":"b"}]}}""")]
    [InlineData("""{"packages":{"downloader":[{"name":"bad \uD800 surrogate"}]}}""")]
    public async Task An_unreadable_bridge_answer_is_a_502(string answer)
    {
        await SetUpAsync();
        _app.JDownloader.RawAnswer = answer;
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "jdownloader")).Status);
    }

    [Fact]
    public async Task Odd_field_types_and_long_text_from_the_bridge_are_read_defensively()
    {
        await SetUpAsync();
        var longName = new string('n', 20_000);
        _app.JDownloader.RawAnswer = $$$"""
            {"downloader_state":{"x":1},"packages":{"downloader":[
              {"name":{"x":1},"percentage":"lots","speed":[1],"eta":{},"hosts":[{"a":1},"ok.test"],"size":"99999999999999 PB","uuid":{"x":1}},
              {"name":"{{{longName}}}","percentage":250,"speed":"-5 MB/s","eta":"forever","enabled":"yes"},
              "not a package", 7, null],
             "linkgrabber_decrypted":{"not":"a list"},"linkgrabber_failed":true}}
            """;
        using var user = await _app.UserAsync();

        var (status, body) = await DownloaderTestApp.DataAsync(user, "jdownloader");
        var compat = await CompatCalls.GetAsync(user, QueuePath);

        Assert.Equal(HttpStatusCode.OK, status);
        var items = JsonElement.Parse(body).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(("", 0.0), (items[0].GetProperty("name").GetString(), items[0].GetProperty("percent").GetDouble()));
        Assert.Equal((500, 100.0), (items[1].GetProperty("name").GetString()!.Length, items[1].GetProperty("percent").GetDouble()));
        compat.AssertSuccess(null);
        var first = compat.Data.GetProperty("content").GetProperty("queueItems")[0];
        Assert.Equal(["ok.test"], first.GetProperty("hosts").EnumerateArray().Select(h => h.GetString()));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("uuid").ValueKind);
    }

    [Fact]
    public async Task Package_ids_keep_their_digits_and_ids_out_of_range_are_dropped()
    {
        await SetUpAsync();
        _app.JDownloader.RawAnswer = """
            {"downloader_state":"RUNNING","packages":{"downloader":[
              {"name":"a","uuid":12345678901234567891,"links":2},{"name":"b","uuid":1e400,"links":1e999},{"name":"c","uuid":"text-id"}]}}
            """;
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, QueuePath);

        result.AssertSuccess(null);
        var packages = result.Data.GetProperty("content").GetProperty("queueItems").EnumerateArray().ToList();
        Assert.Equal(["12345678901234567891", "null", "\"text-id\""], packages.Select(p => p.GetProperty("uuid").GetRawText()));
        Assert.Equal(["2", "null", "null"], packages.Select(p => p.GetProperty("links").GetRawText()));
    }

    [Theory]
    [InlineData("1.5 GB", 1_610_612_736L)]
    [InlineData("512 B", 512L)]
    [InlineData("768.0 MB", 805_306_368L)]
    [InlineData("0", 0L)]
    [InlineData("lots", 0L)]
    [InlineData("-1 GB", 0L)]
    public void Preformatted_sizes_are_read_as_bytes(string text, long bytes) => Assert.Equal(bytes, JDownloaderClient.Bytes(text));

    [Theory]
    [InlineData("6m:24s", 384L)]
    [InlineData("1d:2h:3m:4.6s", 93_785L)]
    [InlineData("12.0s", 12L)]
    [InlineData("soon", 0L)]
    [InlineData("1h:-2m", 0L)]
    public void Preformatted_times_are_read_as_seconds(string text, long seconds) => Assert.Equal(seconds, JDownloaderClient.Duration(text));
}
