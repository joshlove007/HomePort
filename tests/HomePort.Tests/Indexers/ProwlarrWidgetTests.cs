using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Indexers;
using HomePort.Tests.Monitors;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Prowlarr;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Indexers;

public sealed class ProwlarrWidgetTests : IDisposable
{
    private const string ApiKey = "synthprowlarrkey000000000000000b";
    private const string Passkey = "SYNTHPASSKEY77";
    private const string IndexerSecret = "SYNTH-INDEXER-COOKIE";
    private const string Base = "http://prowlarr.test:9696";
    private const string Type = ProwlarrWidget.TypeId;
    private const string Guid = $"https://tracker.example.test/download.php?id=1&passkey={Passkey}";

    // Prowlarr's API v1 answers, as its API docs describe them, for made-up indexers. Indexer definitions carry the
    // indexers' own credentials in their fields; releases carry proxied links with the API key and guids with passkeys.
    private const string Indexers = $$"""
        [{"id": 1, "name": "Synthetic Public", "enable": true, "protocol": "torrent", "privacy": "public",
          "fields": [{"name": "cookie", "value": "{{IndexerSecret}}"}]},
         {"id": 2, "name": "Usenet Synth", "enable": true, "protocol": "usenet", "privacy": "private"},
         {"id": 3, "name": "Old One", "enable": false, "protocol": "torrent", "privacy": "public"}]
        """;

    private const string Status = """[{"id": 7, "indexerId": 2, "disabledTill": "2099-01-01T00:00:00Z", "mostRecentFailure": "2026-12-18T10:00:00Z"}]""";

    private const string Stats = """
        {"id": 1, "indexers": [{"indexerId": 1, "indexerName": "Synthetic Public", "averageResponseTime": 340, "numberOfQueries": 120,
          "numberOfGrabs": 4, "numberOfFailedQueries": 2, "numberOfFailedGrabs": 0}], "userAgents": [], "hosts": []}
        """;

    private const string Health = """
        [{"source": "IndexerStatusCheck", "type": "warning", "message": "Indexers unavailable due to failures: Usenet Synth", "wikiUrl": "https://wiki.example.test/"},
         {"source": "UpdateCheck", "type": "ok", "message": "fine"}]
        """;

    private const string Releases = $$"""
        [{"guid": "{{Guid}}", "indexerId": 1, "indexer": "Synthetic Public", "title": "Ubuntu 24.04", "size": 6000000000, "seeders": 50, "leechers": 3,
          "grabs": 12, "publishDate": "2026-12-15T08:00:00Z", "protocol": "torrent", "categories": [{"id": 4000, "name": "PC"}],
          "infoUrl": "https://tracker.example.test/details.php?id=1",
          "downloadUrl": "http://prowlarr.test:9696/1/download?apikey={{ApiKey}}&link=abc&file=Ubuntu",
          "magnetUrl": "http://prowlarr.test:9696/1/download?apikey={{ApiKey}}&link=magnet&file=Ubuntu"},
         {"guid": "nzb-2", "indexerId": 2, "indexer": "Usenet Synth", "title": "Ubuntu 22.04 NZB", "size": 4000000000, "protocol": "usenet",
          "publishDate": "2026-11-15T08:00:00Z", "infoUrl": "https://usenet.example.test/details/2?apikey=SYNTHUSENETKEY"}]
        """;

    private readonly MonitorTestApp _app = new("prowlarr", TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public ProwlarrWidgetTests()
    {
        _app.Upstream.Respond = request =>
        {
            if (!request.Headers.TryGetValues("X-Api-Key", out var keys) || keys.Single() != ApiKey)
            {
                return FakeUpstream.Status(HttpStatusCode.Unauthorized);
            }

            return (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/api/v1/indexer") => FakeUpstream.Json(Indexers),
                ("GET", "/api/v1/indexerstatus") => FakeUpstream.Json(Status),
                ("GET", "/api/v1/indexerstats") => FakeUpstream.Json(Stats),
                ("GET", "/api/v1/health") => FakeUpstream.Json(Health),
                ("GET", "/api/v1/search") => FakeUpstream.Json(Releases),
                ("POST", "/api/v1/search") => Grab(request),
                _ => FakeUpstream.Status(HttpStatusCode.NotFound),
            };
        };
        _app.Configure = services => services.AddSingleton(new UpstreamCache<ProwlarrReading>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }));
    }

    public void Dispose() => _app.Dispose();

    /// <summary>Prowlarr only grabs a release it found recently: the guid and indexer must match one of its results.</summary>
    private static HttpResponseMessage Grab(HttpRequestMessage request)
    {
        var body = JsonElement.Parse(request.Content!.ReadAsStringAsync(Cancel).GetAwaiter().GetResult());
        return body.GetProperty("guid").GetString() == Guid && body.GetProperty("indexerId").GetInt32() == 1
            ? FakeUpstream.Json(body.GetRawText())
            : FakeUpstream.Status(HttpStatusCode.NotFound);
    }

    private async Task SetUpAsync(bool blackhole = true, string? apiKey = ApiKey, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync("homepage.prowlarr", new IndexerSettings { Url = Base, BlackholeDownload = blackhole });
        if (apiKey is not null)
        {
            await _app.SetSecretAsync("homepage.prowlarr.apiKey", apiKey);
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> SearchAsync(HttpClient client)
    {
        using var response = await client.GetHomepageDataAsync(new Uri("/homepage/prowlarr/search?q=ubuntu", UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, string? send)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/homepage/prowlarr/download", UriKind.Relative)) { Content = JsonContent.Create(new { send }) };
        request.Headers.Add("X-HomePort-Homepage", "1");
        using var response = await client.SendAsync(request, Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private List<HttpRequestMessage> Grabs => [.. _app.Upstream.Requests.Where(r => r.Method == HttpMethod.Post)];

    private static void AssertNoSecrets(string text)
    {
        foreach (var secret in new[] { ApiKey, Passkey, IndexerSecret, "SYNTHUSENETKEY", "prowlarr.test", "download.php" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_card_shows_health_and_the_indexers_failing_first_with_last_weeks_numbers()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("3 indexers · 2 on · 1 failing", data.GetProperty("summary").GetString());
        Assert.Equal("Indexers unavailable due to failures: Usenet Synth", Assert.Single(data.GetProperty("health").EnumerateArray()).GetProperty("message").GetString());
        var rows = data.GetProperty("indexers").EnumerateArray().ToList();
        Assert.Equal([("Usenet Synth", "Failing"), ("Synthetic Public", "OK"), ("Old One", "Off")],
            rows.Select(r => (r.GetProperty("name").GetString(), r.GetProperty("status").GetString())));
        Assert.Equal("120 queries · 4 grabs · 2 failed · 340 ms", rows[1].GetProperty("meta").GetString());
        Assert.Contains(_app.Upstream.Paths, p => p.StartsWith("/api/v1/indexerstats?startDate=", StringComparison.Ordinal));
        Assert.All(_app.Upstream.Requests, r => Assert.DoesNotContain(ApiKey, r.RequestUri!.ToString(), StringComparison.Ordinal));
        AssertNoSecrets(body);
    }

    [Fact]
    public async Task Status_stats_and_health_that_fail_still_leave_the_indexer_list()
    {
        var answer = _app.Upstream.Respond;
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/indexerstats" => throw new TaskCanceledException("timed out"),
            "/api/v1/indexerstatus" or "/api/v1/health" => throw new HttpRequestException(FakeUpstream.ErrorDetail),
            _ => answer(request),
        };
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("3 indexers · 2 on", data.GetProperty("summary").GetString());
        Assert.Empty(data.GetProperty("health").EnumerateArray());
        Assert.All(data.GetProperty("indexers").EnumerateArray(), row => Assert.Equal(string.Empty, row.GetProperty("meta").GetString()));
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_never_shows_guids_or_proxied_links_and_only_admins_get_a_token()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var (status, body) = await SearchAsync(user);
        var (_, managerBody) = await SearchAsync(coAdmin);

        Assert.Equal(HttpStatusCode.OK, status);
        var results = JsonElement.Parse(body).GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["Ubuntu 24.04", "Ubuntu 22.04 NZB"], results.Select(r => r.GetProperty("title").GetString()));
        Assert.Equal(("Synthetic Public", "PC"), (results[0].GetProperty("indexer").GetString(), results[0].GetProperty("category").GetString()));
        Assert.Equal("https://tracker.example.test/details.php?id=1", results[0].GetProperty("details").GetString());
        // A details link with an API key in it isn't one to hand out.
        Assert.Equal(JsonValueKind.Null, results[1].GetProperty("details").ValueKind);
        Assert.True(results[1].GetProperty("usenet").GetBoolean());
        Assert.All(results, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("send").ValueKind));
        AssertNoSecrets(body);
        AssertNoSecrets(managerBody);
        Assert.Equal("Send to download client", JsonElement.Parse(managerBody).GetProperty("sendLabel").GetString());
        Assert.False(string.IsNullOrEmpty(JsonElement.Parse(managerBody).GetProperty("results")[0].GetProperty("send").GetString()));
        Assert.Contains(_app.Upstream.Paths, p => p == "/api/v1/search?query=ubuntu&type=search&limit=100&offset=0");
    }

    [Fact]
    public async Task A_token_grabs_its_release_and_a_forged_one_never_reaches_prowlarr()
    {
        await SetUpAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        using var user = await _app.UserAsync();
        var token = JsonElement.Parse((await SearchAsync(coAdmin)).Body).GetProperty("results")[0].GetProperty("send").GetString();

        var forged = await SendAsync(coAdmin, token![..^4] + "AAAA");
        var notAllowed = await SendAsync(user, token);
        Assert.Empty(Grabs);
        var sent = await SendAsync(coAdmin, token);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, forged.Status);
        Assert.Equal(HttpStatusCode.Forbidden, notAllowed.Status);
        Assert.Equal(HttpStatusCode.OK, sent.Status);
        Assert.Equal("Sent to Prowlarr's download client", JsonElement.Parse(sent.Body).GetProperty("message").GetString());
        // The fake only accepts the guid and indexer of its own result.
        Assert.Single(Grabs);
        Assert.Contains("indexer 1", Assert.Single(await _app.Factory.AuditAsync("homepage.download")).Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_token_only_sends_its_release_to_the_server_and_key_that_found_it(bool changeKey)
    {
        await SetUpAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        var token = JsonElement.Parse((await SearchAsync(coAdmin)).Body).GetProperty("results")[0].GetProperty("send").GetString();

        if (changeKey)
        {
            await _app.SetSecretAsync("homepage.prowlarr.apiKey", "synthotherprowlarrkey00000000000");
        }
        else
        {
            await _app.SaveAsync("homepage.prowlarr", new IndexerSettings { Url = "http://other-prowlarr.test:9696/", BlackholeDownload = true });
        }

        var (status, _) = await SendAsync(coAdmin, token);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Empty(Grabs);
    }

    [Fact]
    public async Task A_release_prowlarr_no_longer_has_asks_for_a_new_search()
    {
        _app.Upstream.Respond = request => request.Method == HttpMethod.Post
            ? FakeUpstream.Status(HttpStatusCode.NotFound)
            : FakeUpstream.Json(Releases);
        await SetUpAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        var token = JsonElement.Parse((await SearchAsync(coAdmin)).Body).GetProperty("results")[0].GetProperty("send").GetString();

        var (status, body) = await SendAsync(coAdmin, token);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("Prowlarr no longer has that result. Search again.", JsonElement.Parse(body).GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_compat_routes_search_send_and_test_with_prowlarrs_names()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var search = await CompatCalls.GetAsync(user, "/api/v2/homepage/prowlarr/ubuntu");
        var managerSearch = await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/prowlarr/ubuntu");
        var token = managerSearch.Data[0].GetProperty("token").GetString();
        var sent = await CompatCalls.PostAsync(coAdmin, "/api/v2/homepage/prowlarr/download/", new { token });
        var missing = await CompatCalls.PostAsync(coAdmin, "/api/v2/homepage/prowlarr/download/", new { guid = Guid, indexerId = 1 });
        var test = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/prowlarr", new { });

        search.AssertSuccess(null);
        var first = search.Data[0];
        Assert.Equal(("Ubuntu 24.04", 1, 50, 3), (first.GetProperty("title").GetString(), first.GetProperty("indexerId").GetInt32(),
            first.GetProperty("seeders").GetInt32(), first.GetProperty("leechers").GetInt32()));
        Assert.Equal("PC", first.GetProperty("categories")[0].GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("token").ValueKind);
        Assert.False(first.TryGetProperty("guid", out _));
        AssertNoSecrets(search.Data.GetRawText());
        AssertNoSecrets(managerSearch.Data.GetRawText());
        sent.AssertSuccess("Sent to Prowlarr's download client");
        missing.AssertError(HttpStatusCode.UnprocessableEntity, "token was not supplied");
        test.AssertSuccess("API Connection succeeded");
    }

    [Fact]
    public async Task A_refused_key_is_the_cards_credentials_failure()
    {
        await SetUpAsync(apiKey: "wrongsyntheticprowlarrkey0000000");
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/prowlarr/ubuntu")).AssertError(HttpStatusCode.Conflict, "Prowlarr response error - Check API key");
        (await CompatCalls.PostAsync(await _app.UserAsync(GroupLevels.CoAdmin), "/api/v2/test/prowlarr", new { }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "URL and/or Token not setup correctly");
    }

    [Fact]
    public async Task An_unreachable_or_stalled_prowlarr_never_holds_the_request_or_leaks_its_error()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var card = await MonitorTestApp.CardAsync(user, Type);
        var search = await SearchAsync(user);

        Assert.Equal(HttpStatusCode.BadGateway, card.Status);
        Assert.Equal(HttpStatusCode.BadGateway, search.Status);
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/prowlarr", new { })).AssertError(HttpStatusCode.InternalServerError, "Prowlarr connection error");
        Assert.DoesNotContain("leaky-detail", card.Body + search.Body, StringComparison.Ordinal);
        _app.AssertNotLogged(ApiKey);

        using var stalled = new MonitorTestApp("prowlarr", TimeSpan.FromSeconds(1));
        stalled.Upstream.StallBody = true;
        await stalled.AddItemAsync(Type);
        await stalled.SaveAsync("homepage.prowlarr", new IndexerSettings { Url = Base });
        await stalled.SetSecretAsync("homepage.prowlarr.apiKey", ApiKey);
        using var viewer = await stalled.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(viewer, Type)).Status);
        Assert.True(stalled.Upstream.StalledReadsCancelled > 0);
    }
}
