using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Indexers;
using HomePort.Integrations.Jackett;
using HomePort.Tests.Monitors;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Jackett;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Indexers;

public sealed class JackettWidgetTests : IDisposable
{
    private const string ApiKey = "synthjackettkey0000000000000000a";
    private const string Passkey = "SYNTHPASSKEY42";
    private const string Base = "http://jackett.test:9117/jk/";
    private const string Type = JackettWidget.TypeId;
    private const string SearchPath = "/homepage/jackett/search?q=ubuntu";
    private const string SendPath = "/homepage/jackett/download";
    private const string BlackholeLink = "bh/synthpublic/?path=QUJDZGVm&file=Ubuntu%2024.04";

    // Jackett's JSON search over every indexer, as its API returns it, for made-up trackers. Link, Guid, MagnetUri and
    // Poster carry the API key or a tracker passkey, as Jackett's do.
    private static readonly string Results = $$"""
        {"Results": [
          {"Tracker": "Synthetic Private", "TrackerId": "synthprivate", "CategoryDesc": "PC/ISO", "Title": "Ubuntu Server 24.04",
           "Guid": "https://private.example.test/download.php?id=2&passkey={{Passkey}}",
           "Link": "http://jackett.test:9117/jk/dl/synthprivate/?jackett_apikey={{ApiKey}}&path=WFla&file=Server",
           "Details": "https://private.example.test/details.php?id=2&torrent_pass={{Passkey}}",
           "PublishDate": "2026-12-01T10:00:00+01:00", "Size": 2600000000, "Seeders": 5, "Peers": 1, "BlackholeLink": null},
          {"Tracker": "Synthetic Public", "TrackerId": "synthpublic", "CategoryDesc": "PC/ISO", "Title": "Ubuntu 24.04",
           "Guid": "magnet:?xt=urn:btih:abc&tr=https%3A%2F%2Ftracker.example.test%2Fannounce%3Fpasskey%3D{{Passkey}}",
           "Link": "http://jackett.test:9117/jk/dl/synthpublic/?jackett_apikey={{ApiKey}}&path=QUJDZGVm&file=Ubuntu+24.04",
           "BlackholeLink": "http://jackett.test:9117/jk/bh/synthpublic/?jackett_apikey={{ApiKey}}&path=QUJDZGVm&file=Ubuntu+24.04",
           "MagnetUri": "magnet:?xt=urn:btih:abc&tr=https%3A%2F%2Ftracker.example.test%2Fannounce%3Fpasskey%3D{{Passkey}}",
           "Poster": "http://jackett.test:9117/jk/img/synthpublic/?jackett_apikey={{ApiKey}}&path=cG9zdGVy&file=poster",
           "Details": "https://public.example.test/torrent/1", "PublishDate": "2026-12-15T08:00:00Z", "Size": 6000000000, "Grabs": 9,
           "Seeders": 120, "Peers": 10}
        ],
        "Indexers": [{"ID": "synthpublic", "Name": "Synthetic Public", "Status": 2, "Results": 1, "Error": null},
                     {"ID": "synthprivate", "Name": "Synthetic Private", "Status": 2, "Results": 1, "Error": null},
                     {"ID": "broken", "Name": "Broken", "Status": 1, "Results": 0, "Error": "Login failed for http://broken.test/?pass={{Passkey}}"}]}
        """;

    private const string IndexerList = """
        <?xml version="1.0" encoding="UTF-8"?>
        <indexers>
          <indexer id="synthpublic" configured="true"><title>Synthetic Public</title><type>public</type></indexer>
          <indexer id="synthprivate" configured="true"><title>Synthetic Private</title><type>private</type></indexer>
        </indexers>
        """;

    private readonly MonitorTestApp _app = new(IndexerAppName, TimeSpan.FromMinutes(2));

    private const string IndexerAppName = "jackett";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public JackettWidgetTests()
    {
        _app.Upstream.Respond = request =>
        {
            var query = request.RequestUri!.Query;
            if (!query.Contains($"apikey={ApiKey}", StringComparison.Ordinal))
            {
                return FakeUpstream.Status(HttpStatusCode.Unauthorized);
            }

            return request.RequestUri.AbsolutePath switch
            {
                "/jk/api/v2.0/indexers/all/results/torznab/api" => FakeUpstream.Text(IndexerList, "application/rss+xml"),
                "/jk/api/v2.0/indexers/all/results" => FakeUpstream.Json(Results),
                "/jk/bh/synthpublic/" when query.Contains("path=QUJDZGVm", StringComparison.Ordinal) => FakeUpstream.Json("""{"result": "success"}"""),
                "/jk/bh/synthpublic/" => FakeUpstream.Json("""{"result": "error", "error": "Blackhole directory does not exist: C:\\synthetic\\folder"}"""),
                _ => FakeUpstream.Status(HttpStatusCode.NotFound),
            };
        };
        _app.Configure = services => services.AddSingleton(new UpstreamCache<JackettReading>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }));
    }

    public void Dispose() => _app.Dispose();

    private async Task SetUpAsync(bool blackhole = true, string? apiKey = ApiKey, string url = Base, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync("homepage.jackett", new IndexerSettings { Url = url, BlackholeDownload = blackhole });
        if (apiKey is not null)
        {
            await _app.SetSecretAsync("homepage.jackett.apiKey", apiKey);
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> SearchAsync(HttpClient client, string path = SearchPath)
    {
        using var response = await client.GetHomepageDataAsync(new Uri(path, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, string? send)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SendPath, UriKind.Relative)) { Content = JsonContent.Create(new { send }) };
        request.Headers.Add("X-HomePort-Homepage", "1");
        using var response = await client.SendAsync(request, Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private int BlackholeCalls => _app.Upstream.Requests.Count(r => r.RequestUri!.AbsolutePath.StartsWith("/jk/bh/", StringComparison.Ordinal));

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Passkey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("jackett.test", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_jackett()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/jackett/ubuntu")).AssertError(HttpStatusCode.Conflict, "homepageJackettEnabled module is not enabled");

        await SetUpAsync(url: string.Empty, apiKey: null, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await SearchAsync(guest)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SearchAsync(user)).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/jackett/ubuntu")).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/jackett/ubuntu")).AssertError(HttpStatusCode.UnprocessableEntity, "jackettURL was not supplied");
        await _app.SaveAsync("homepage.jackett", new IndexerSettings { Url = Base });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await MonitorTestApp.CardAsync(power, Type)).Status);
        (await CompatCalls.GetAsync(power, "/api/v2/homepage/jackett/ubuntu")).AssertError(HttpStatusCode.UnprocessableEntity, "jackettToken was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_lists_the_indexers_jackett_searches()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Searches 2 indexers", data.GetProperty("summary").GetString());
        Assert.Equal(["Synthetic Private", "Synthetic Public"], data.GetProperty("indexers").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal("Synthetic Private (private)", data.GetProperty("indexers")[0].GetProperty("label").GetString());
        AssertNoSecrets(body);
    }

    [Fact]
    public async Task A_search_shows_safe_results_and_only_admins_get_a_blackhole_key()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var (status, body) = await SearchAsync(user);
        var (_, managerBody) = await SearchAsync(coAdmin);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        var results = data.GetProperty("results").EnumerateArray().ToList();
        // Best seeded first; the private tracker's details link has a passkey in it, so it's left out.
        Assert.Equal(["Ubuntu 24.04", "Ubuntu Server 24.04"], results.Select(r => r.GetProperty("title").GetString()));
        Assert.Equal("https://public.example.test/torrent/1", results[0].GetProperty("details").GetString());
        Assert.Equal(JsonValueKind.Null, results[1].GetProperty("details").ValueKind);
        Assert.StartsWith("5.6 GB · 120 seeders · 10 peers · ", results[0].GetProperty("meta").GetString(), StringComparison.Ordinal);
        Assert.Equal("1 of 3 indexers couldn't search.", data.GetProperty("note").GetString());
        Assert.All(results, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("send").ValueKind));
        Assert.Equal(JsonValueKind.Null, data.GetProperty("sendLabel").ValueKind);
        AssertNoSecrets(body);

        var managerResults = JsonElement.Parse(managerBody).GetProperty("results");
        Assert.Equal(BlackholeLink, managerResults[0].GetProperty("send").GetString());
        Assert.Equal(JsonValueKind.Null, managerResults[1].GetProperty("send").ValueKind);
        AssertNoSecrets(managerBody);
        Assert.Contains(_app.Upstream.Paths, p => p == $"/jk/api/v2.0/indexers/all/results?apikey={ApiKey}&Query=ubuntu");
        _app.AssertNotLogged(ApiKey);
    }

    [Fact]
    public async Task Sending_to_the_blackhole_needs_the_switch_and_an_admin_and_adds_the_stored_key()
    {
        await SetUpAsync(blackhole: false);
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var off = await SendAsync(coAdmin, BlackholeLink);
        await _app.SaveAsync("homepage.jackett", new IndexerSettings { Url = Base, BlackholeDownload = true });
        var notAllowed = await SendAsync(user, BlackholeLink);
        Assert.Equal(0, BlackholeCalls);
        var sent = await SendAsync(coAdmin, BlackholeLink);

        Assert.Equal(HttpStatusCode.Conflict, off.Status);
        Assert.Contains("homepageJackettBackholeDownload module is not enabled", off.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, notAllowed.Status);
        Assert.Equal(HttpStatusCode.OK, sent.Status);
        Assert.Equal("Sent to Jackett's blackhole folder", JsonElement.Parse(sent.Body).GetProperty("message").GetString());
        Assert.Equal($"/jk/bh/synthpublic/?jackett_apikey={ApiKey}&path=QUJDZGVm&file=Ubuntu%2024.04",
            Assert.Single(_app.Upstream.Requests, r => r.RequestUri!.AbsolutePath.StartsWith("/jk/bh/", StringComparison.Ordinal)).RequestUri!.PathAndQuery);
        var audit = Assert.Single(await _app.Factory.AuditAsync("homepage.download"));
        Assert.Contains("synthpublic", audit.Detail, StringComparison.Ordinal);
        AssertNoSecrets(sent.Body);
    }

    [Theory]
    [InlineData("http://evil.test/jk/bh/synthpublic/?path=QUJDZGVm")]
    [InlineData("//evil.test/jk/bh/synthpublic/?path=QUJDZGVm")]
    [InlineData("http://jackett.test:9118/jk/bh/synthpublic/?path=QUJDZGVm")]
    [InlineData("https://jackett.test:9117/jk/bh/synthpublic/?path=QUJDZGVm")]
    [InlineData("http://jackett.test:9117/jk/dl/synthpublic/?path=QUJDZGVm")]
    [InlineData("http://jackett.test:9117/other/bh/synthpublic/?path=QUJDZGVm")]
    [InlineData("../bh/synthpublic/?path=QUJDZGVm")]
    [InlineData("bh/../api/v2.0/indexers/all/results?Query=x")]
    [InlineData("bh/synthpublic/extra/?path=QUJDZGVm")]
    [InlineData("bh/synthpublic/?file=x")]
    [InlineData("bh/synthpublic/?path=../../etc")]
    [InlineData("http://user@jackett.test:9117/jk/bh/synthpublic/?path=QUJDZGVm")]
    [InlineData("")]
    public async Task A_link_that_isnt_jacketts_own_blackhole_route_is_refused_without_a_call(string link)
    {
        await SetUpAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var (status, _) = await SendAsync(coAdmin, link);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Empty(_app.Upstream.Requests);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"Results": {"Title": "Ubuntu"}}""", false)]
    [InlineData("""{"error": "Indexer failed"}""", false)]
    [InlineData("""{"Results": [], "Indexers": []}""", true)]
    public async Task A_search_answer_needs_a_results_list_though_it_may_be_empty(string answer, bool readable)
    {
        await SetUpAsync();
        _app.Upstream.Respond = _ => FakeUpstream.Json(answer);
        using var user = await _app.UserAsync();

        var (status, body) = await SearchAsync(user);

        Assert.Equal(readable ? HttpStatusCode.OK : HttpStatusCode.BadGateway, status);
        Assert.Equal(readable, readable && JsonElement.Parse(body).GetProperty("empty").GetBoolean());
    }

    [Theory]
    [InlineData("https://tracker.example.test/details.php?id=1", "https://tracker.example.test/details.php?id=1")]
    [InlineData("https://tracker.example.test/torrents.php?ID=1&torrentid=2#comments", "https://tracker.example.test/torrents.php?ID=1&torrentid=2")]
    [InlineData("https://forum.example.test/viewtopic.php?t=42", "https://forum.example.test/viewtopic.php?t=42")]
    [InlineData("https://public.example.test/torrent/1", "https://public.example.test/torrent/1")]
    [InlineData("https://public.example.test/torrents/12345/ubuntu-24-04-desktop-amd64", "https://public.example.test/torrents/12345/ubuntu-24-04-desktop-amd64")]
    [InlineData("https://public.example.test/torrent/1234567890123456789", "https://public.example.test/torrent/1234567890123456789")]
    [InlineData("https://tracker.example.test/download/0123456789abcdef0123456789abcdef", null)]
    [InlineData("https://tracker.example.test/download/abcdefabcdefabcdefabcdefabcdefab", null)]
    [InlineData("https://tracker.example.test/details/1/AbCdEfGhIjKlMnOpQrStUv12", null)]
    [InlineData("https://tracker.example.test/rss/passkey/synth", null)]
    [InlineData("https://tracker.example.test/rss/PASS%4Bey/synth", null)]
    [InlineData("https://tracker.example.test/dl/torrent_pass=synth/1", null)]
    [InlineData("https://tracker.example.test/dl/1/torrent_pass%3Dsynth", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&sessionid=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&PHPSESSID=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&session=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&s=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&cookie=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1;sid=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&ApiKey=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&torrent_pass=abc", null)]
    [InlineData("https://tracker.example.test/details.php?id=1&u%69d=7", null)]
    [InlineData("https://tracker.example.test/details;jsessionid=abc?id=1", null)]
    [InlineData("https://tracker.example.test/details%3Bjsessionid=abc?id=1", null)]
    [InlineData("https://tracker.example.test/details%3bjsessionid=abc?id=1", null)]
    [InlineData("https://user:pw@tracker.example.test/details.php?id=1", null)]
    [InlineData("ftp://tracker.example.test/details?id=1", null)]
    public void Details_links_only_keep_parameters_that_name_a_torrent(string url, string? expected) =>
        Assert.Equal(expected, IndexerLinks.SafeDetails(url));

    [Fact]
    public void A_blackhole_link_is_rebuilt_from_its_parts_on_the_configured_base()
    {
        var baseUri = new Uri(Base);

        var absolute = JackettClient.ParseBlackholeLink(baseUri, "http://JACKETT.test:9117/jk/bh/synthpublic/?jackett_apikey=stolen&path=QUJDZGVm&file=Ubuntu+24.04&x=1");
        var relative = JackettClient.ParseBlackholeLink(baseUri, BlackholeLink);

        Assert.Equal(new JackettBlackholeLink("synthpublic", "QUJDZGVm", "Ubuntu 24.04"), absolute);
        Assert.Equal(absolute, relative);
        Assert.Equal(BlackholeLink, JackettClient.RelativeBlackholeLink($"http://public.example.test/jk/bh/synthpublic/?jackett_apikey={ApiKey}&path=QUJDZGVm&file=Ubuntu+24.04"));
    }

    [Fact]
    public async Task Jackett_failing_to_save_says_so_without_echoing_its_error()
    {
        await SetUpAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var (status, body) = await SendAsync(coAdmin, "bh/synthpublic/?path=WFla");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.DoesNotContain("synthetic", body, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _app.Factory.AuditAsync("homepage.download"));
    }

    [Fact]
    public async Task The_compat_routes_search_send_and_test_with_jacketts_names()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var search = await CompatCalls.GetAsync(user, "/api/v2/homepage/jackett/ubuntu");
        var managerSearch = await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/jackett/ubuntu");
        var link = managerSearch.Data.GetProperty("Results")[1].GetProperty("BlackholeLink").GetString();
        using var form = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/homepage/jackett/download/", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent([new("link", link!)]),
        };
        var sent = await CompatCalls.SendAsync(coAdmin, form);
        var refused = await CompatCalls.PostAsync(user, "/api/v2/homepage/jackett/download/", new { link });
        var test = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/jackett", new { });
        var userTest = await CompatCalls.PostAsync(user, "/api/v2/test/jackett", new { });

        search.AssertSuccess(null);
        var results = search.Data.GetProperty("Results").EnumerateArray().ToList();
        Assert.Equal(("Ubuntu Server 24.04", "Synthetic Private", 2600000000L), (results[0].GetProperty("Title").GetString(),
            results[0].GetProperty("Tracker").GetString(), results[0].GetProperty("Size").GetInt64()));
        Assert.All(results, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("BlackholeLink").ValueKind));
        Assert.False(results[0].TryGetProperty("Link", out _));
        AssertNoSecrets(search.Data.GetRawText());
        AssertNoSecrets(managerSearch.Data.GetRawText());
        Assert.Equal(BlackholeLink, link);
        sent.AssertSuccess("Sent to Jackett's blackhole folder");
        refused.AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        test.AssertSuccess("API Connection succeeded");
        userTest.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task A_refused_key_is_the_cards_credentials_failure_and_a_plain_error_elsewhere()
    {
        await SetUpAsync(apiKey: "wrongsyntheticjackettkey00000000");
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);
        var search = await SearchAsync(user);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        Assert.Equal(HttpStatusCode.BadGateway, search.Status);
        Assert.Equal("Jackett didn't accept the API key.", JsonElement.Parse(search.Body).GetProperty("error").GetString());
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/jackett/ubuntu")).AssertError(HttpStatusCode.Conflict, "Jackett response error - Check API key");
    }

    [Fact]
    public async Task An_unreachable_or_stalled_jackett_never_holds_the_request_or_leaks_the_key()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var card = await MonitorTestApp.CardAsync(user, Type);
        var search = await SearchAsync(user);
        var compat = await CompatCalls.GetAsync(user, "/api/v2/homepage/jackett/ubuntu");

        Assert.Equal(HttpStatusCode.BadGateway, card.Status);
        Assert.Equal(HttpStatusCode.BadGateway, search.Status);
        compat.AssertError(HttpStatusCode.InternalServerError, HomepageEndpoints.CompatFailureMessage);
        Assert.DoesNotContain("leaky-detail", card.Body + search.Body, StringComparison.Ordinal);
        _app.AssertNotLogged(ApiKey);

        using var stalled = new MonitorTestApp(IndexerAppName, TimeSpan.FromSeconds(1));
        stalled.Upstream.StallBody = true;
        await stalled.AddItemAsync(Type);
        await stalled.SaveAsync("homepage.jackett", new IndexerSettings { Url = Base });
        await stalled.SetSecretAsync("homepage.jackett.apiKey", ApiKey);
        using var viewer = await stalled.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await SearchAsync(viewer)).Status);
        Assert.True(stalled.Upstream.StalledReadsCancelled > 0);
    }
}
