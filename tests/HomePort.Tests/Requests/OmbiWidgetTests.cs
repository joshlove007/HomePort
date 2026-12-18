using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Ombi;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Ombi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Requests;

public sealed class OmbiWidgetTests : IDisposable
{
    private const string DataPath = "/homepage/data/ombi";
    private const string ListPath = "/api/v2/homepage/ombi/requests";

    private readonly FakeOmbi _ombi = new();
    private readonly SaveAfterSectionRead _saveMeanwhile = new();
    private readonly HomePortFactory _factory;

    public OmbiWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(_saveMeanwhile));
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(OmbiSource.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _ombi);
                }
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _ombi.Dispose();
    }

    private static OmbiSettings Settings(Action<OmbiSettings>? change = null)
    {
        var settings = new OmbiSettings { Url = FakeOmbi.BaseUrl, RequestGroupId = GroupLevels.User };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(OmbiSettings? settings = null, string? apiKey = FakeOmbi.ApiKey, int groupId = GroupLevels.User)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = OmbiWidget.TypeId, Enabled = true, Order = 13, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(OmbiSettings.Section, settings ?? Settings(), Cancel);
        if (apiKey is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OmbiSettings.ApiKeySecret, apiKey, Cancel);
        }
    }

    /// <summary>A signed-in client and caller; with <paramref name="username"/>, an account whose identifiers HomePort vouches for.</summary>
    private async Task<(HttpClient Client, CurrentUser Caller)> UserAsync(int groupId = GroupLevels.User, string? username = null, string? email = null)
    {
        var user = await _factory.AddUserAsync(username ?? CompatCalls.Unique("ombi"), groupId);
        if (username is not null)
        {
            await _factory.UpdateAsync(async db =>
            {
                var row = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
                row.Email = email;
                row.IdentifiersTrusted = true;
                await db.SaveChangesAsync(Cancel);
            });
        }

        var client = await _factory.SignedInClientAsync(user);
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return (client, new CurrentUser(user.Id, user.Username, groupId, session.Id));
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetHomepageDataAsync(new Uri(path, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private static List<JsonElement> Rows(string body) => [.. JsonElement.Parse(body).GetProperty("requests").EnumerateArray()];

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(FakeOmbi.ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("@example.test", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_widget_follows_the_gate_and_organizrs_keys()
    {
        var widget = Assert.Single(HomepageWidgets.Discover().All, w => w.Type == "ombi");
        Assert.Equal(("homepageOmbiEnabled", OmbiSettings.Section, 13), (widget.EnabledKey, widget.SettingsSection, widget.Attribute.Order));

        await SetUpAsync(Settings(s => s.Url = string.Empty), apiKey: null);
        var (user, _) = await UserAsync();
        using (user)
        {
            (await CompatCalls.GetAsync(user, ListPath)).AssertError(HttpStatusCode.UnprocessableEntity, "ombiURL was not supplied");
            await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(OmbiSettings.Section, Settings(), Cancel));
            (await CompatCalls.GetAsync(user, ListPath)).AssertError(HttpStatusCode.UnprocessableEntity, "ombiToken was not supplied");
        }

        Assert.Empty(_ombi.Calls);
    }

    [Fact]
    public async Task The_card_lists_movies_and_each_persons_series_request_newest_first()
    {
        await SetUpAsync(Settings(s => s.Alias = true));
        var (user, _) = await UserAsync();
        var (coAdmin, _) = await UserAsync(GroupLevels.CoAdmin);
        using (user)
        using (coAdmin)
        {
            var (status, body) = await GetAsync(user, DataPath);
            var (_, managerBody) = await GetAsync(coAdmin, DataPath);

            Assert.Equal(HttpStatusCode.OK, status);
            var rows = Rows(body);
            Assert.Equal(["32", "21", "31", "22"], rows.Select(r => r.GetProperty("id").GetString()));
            Assert.Equal(["Ombi Series", "Ombi Movie", "Ombi Series", "Old Ombi Movie"], rows.Select(r => r.GetProperty("title").GetString()));
            Assert.Equal(["Approved", "Pending approval", "Declined", "Available"], rows.Select(r => r.GetProperty("status").GetString()));
            Assert.Equal(["tv", "movie", "tv", "movie"], rows.Select(r => r.GetProperty("type").GetString()));
            Assert.All(rows, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("requestedBy").ValueKind));
            AssertNoSecrets(body);

            Assert.Equal(["bob", "Ally", "Ally", "bob"], Rows(managerBody).Select(r => r.GetProperty("requestedBy").GetString()));
            AssertNoSecrets(managerBody);
        }
    }

    [Fact]
    public async Task Names_that_are_email_addresses_are_never_shown_but_still_match_and_request()
    {
        _ombi.RawMovies = """
            [
              {"id":21,"title":"Ombi Movie","theMovieDbId":100,"approved":false,"available":false,"denied":false,"requestedDate":"2026-12-02T10:00:00",
               "releaseDate":"2021-01-01T00:00:00","requestedUser":{"userName":"carol@example.test","alias":"Carol C","email":"carol@example.test"}},
              {"id":22,"title":"Old Ombi Movie","theMovieDbId":101,"approved":true,"available":true,"denied":false,"requestedDate":"2026-09-02T10:00:00",
               "releaseDate":"2001-01-01T00:00:00","requestedUser":{"userName":"dave","alias":"dave@example.test","email":"dave@example.test"}}
            ]
            """;
        _ombi.Users.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = "u4", ["userName"] = "dave", ["alias"] = "dave@example.test", ["emailAddress"] = "dave@example.test" });
        await SetUpAsync(Settings(s => s.LimitUser = true));
        var (coAdmin, _) = await UserAsync(GroupLevels.CoAdmin);
        var (dave, _) = await UserAsync(username: "dave");
        using (coAdmin)
        using (dave)
        {
            var (_, card) = await GetAsync(coAdmin, DataPath);
            Assert.Equal(["bob", OmbiUser.Unnamed, "alice", "dave"], Rows(card).Select(r => r.GetProperty("requestedBy").GetString()));
            AssertNoSecrets(card);

            await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(OmbiSettings.Section, Settings(s => { s.LimitUser = true; s.Alias = true; }), Cancel));
            var list = await CompatCalls.GetAsync(coAdmin, ListPath);
            Assert.Equal(["bob", "Carol C", "Ally", "dave"], list.Data.GetProperty("content").EnumerateArray().Select(r => r.GetProperty("requestedUser").GetString()));
            AssertNoSecrets(list.Data.GetRawText());

            // Dave is still matched, and requests, by his Ombi user name.
            Assert.Equal(["22"], Rows((await GetAsync(dave, DataPath)).Body).Select(r => r.GetProperty("id").GetString()));
            Assert.Equal(HttpStatusCode.OK, (await OverseerrWidgetTests.PostAsync(dave, OmbiEndpoints.RequestPath, new { type = "movie", id = "400" })).Status);
            Assert.Equal("dave", _ombi.Changes["POST /api/v1/Request/movie"].UserName);
        }
    }

    [Fact]
    public async Task A_search_is_allowed_and_sent_with_one_settings_snapshot()
    {
        await SetUpAsync();
        var (alice, _) = await UserAsync(username: "alice");
        using (alice)
        {
            // An admin saves another key right after the request read the widget's settings (and its request group).
            _saveMeanwhile.Arm(OmbiSettings.Section, async () =>
            {
                await using var scope = _factory.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OmbiSettings.ApiKeySecret, "synthetic-moved-key", CancellationToken.None);
            });

            var (status, _) = await GetAsync(alice, OmbiEndpoints.SearchPath + "?q=ombi");
            await _saveMeanwhile.Saved!;

            Assert.Equal(HttpStatusCode.OK, status);
        }
    }

    [Fact]
    public async Task A_limited_list_shows_only_the_callers_own_requests_and_fails_closed()
    {
        await SetUpAsync(Settings(s => s.LimitUser = true));
        var (alice, _) = await UserAsync(username: "alice");
        var (stranger, _) = await UserAsync();
        using (alice)
        using (stranger)
        {
            Assert.Equal(["21", "31"], Rows((await GetAsync(alice, DataPath)).Body).Select(r => r.GetProperty("id").GetString()));

            var lists = _ombi.ListCalls;
            var (_, body) = await GetAsync(stranger, DataPath);
            Assert.Empty(Rows(body));
            Assert.Equal(OmbiSource.Unlinked, JsonElement.Parse(body).GetProperty("notice").GetString());
            Assert.Equal(lists, _ombi.ListCalls);
        }
    }

    [Fact]
    public async Task Requests_are_made_as_the_callers_ombi_account()
    {
        await SetUpAsync(Settings(s => s.TvDefault = "first"));
        var (alice, _) = await UserAsync(username: "alice");
        var (stranger, _) = await UserAsync();
        using (alice)
        using (stranger)
        {
            var (status, body) = await GetAsync(alice, OmbiEndpoints.SearchPath + "?q=ombi");
            Assert.Equal(HttpStatusCode.OK, status);
            var results = JsonElement.Parse(body).GetProperty("results").EnumerateArray().ToList();
            Assert.Equal([false, true, false], results.Select(r => r.GetProperty("canRequest").GetBoolean()));

            Assert.Equal(HttpStatusCode.OK, (await OverseerrWidgetTests.PostAsync(alice, OmbiEndpoints.RequestPath, new { type = "movie", id = "400" })).Status);
            Assert.Equal(("{\"theMovieDbId\":400}", "alice"), _ombi.Changes["POST /api/v1/Request/movie"]);

            Assert.Equal(HttpStatusCode.OK, (await OverseerrWidgetTests.PostAsync(alice, OmbiEndpoints.RequestPath, new { type = "tv", id = "300" })).Status);
            var tv = JsonElement.Parse(_ombi.Changes["POST /api/v1/Request/tv"].Body);
            Assert.Equal((300, false, true, false), (tv.GetProperty("tvDbId").GetInt32(), tv.GetProperty("requestAll").GetBoolean(),
                tv.GetProperty("firstSeason").GetBoolean(), tv.GetProperty("latestSeason").GetBoolean()));

            var refused = await OverseerrWidgetTests.PostAsync(alice, OmbiEndpoints.RequestPath, new { type = "movie", id = "999" });
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Equal("This has already been requested", JsonElement.Parse(refused.Body).GetProperty("error").GetString());

            var unlinked = await OverseerrWidgetTests.PostAsync(stranger, OmbiEndpoints.RequestPath, new { type = "movie", id = "401" });
            Assert.Equal(HttpStatusCode.Forbidden, unlinked.Status);
            Assert.DoesNotContain("401", _ombi.Changes["POST /api/v1/Request/movie"].Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_card_offers_requesting_only_with_an_ombi_account_and_never_loads_cross_site()
    {
        await SetUpAsync();
        var (alice, _) = await UserAsync(username: "alice");
        var (carol, _) = await UserAsync(username: "carol");
        using (alice)
        using (carol)
        {
            Assert.True(JsonElement.Parse((await GetAsync(alice, DataPath)).Body).GetProperty("canRequest").GetBoolean());
            Assert.False(JsonElement.Parse((await GetAsync(carol, DataPath)).Body).GetProperty("canRequest").GetBoolean());

            var calls = _ombi.Calls.Count;
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataPath, UriKind.Relative));
            request.Headers.Add(HomepageEndpoints.RequestHeader, "1");
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var response = await alice.SendAsync(request, Cancel);
            var data = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

            Assert.Equal(HomePort.Web.Homepage.Widgets.Requests.RequestCard.OpenTheHomepage, data.GetProperty("notice").GetString());
            Assert.Equal(calls, _ombi.Calls.Count);
        }
    }

    [Fact]
    public async Task An_email_an_ombi_account_set_itself_never_matches()
    {
        // Ombi lets an account change its own email: Mallory set Carol's, which must not make it Carol's account.
        _ombi.Users.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = "u3", ["userName"] = "mallory", ["emailAddress"] = "carol@example.test" });
        await SetUpAsync(Settings(s => s.LimitUser = true));
        var (carol, _) = await UserAsync(username: "carol", email: "carol@example.test");
        using (carol)
        {
            var (_, body) = await GetAsync(carol, DataPath);
            Assert.Equal(OmbiSource.Unlinked, JsonElement.Parse(body).GetProperty("notice").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await OverseerrWidgetTests.PostAsync(carol, OmbiEndpoints.RequestPath, new { type = "movie", id = "400" })).Status);
            Assert.Empty(_ombi.Changes);
        }
    }

    [Theory]
    [InlineData("..")]
    [InlineData(" . ")]
    public async Task Dot_only_searches_never_become_path_steps(string query)
    {
        await SetUpAsync();
        var (alice, _) = await UserAsync(username: "alice");
        using (alice)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GetAsync(alice, OmbiEndpoints.SearchPath + "?q=" + Uri.EscapeDataString(query))).Status);
        }

        using var http = new HttpClient(_ombi, disposeHandler: false) { BaseAddress = new Uri(FakeOmbi.BaseUrl + "/") };
        await Assert.ThrowsAsync<HomePort.Integrations.IntegrationException>(() => new OmbiClient(http).SearchAsync(FakeOmbi.ApiKey, "tv", query, Cancel));
        Assert.DoesNotContain(_ombi.Calls, c => c.Contains("Search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dots_in_a_search_stay_inside_one_path_segment()
    {
        await SetUpAsync();
        var (alice, _) = await UserAsync(username: "alice");
        using (alice)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(alice, OmbiEndpoints.SearchPath + "?q=" + Uri.EscapeDataString("../x.y"))).Status);
        }

        Assert.Equal(["POST /api/v1/Search/movie", "GET /api/v1/Search/tv/..%2Fx.y"], _ombi.Calls.Where(c => c.Contains("Search", StringComparison.Ordinal)));
        Assert.Equal("{\"searchTerm\":\"../x.y\"}", _ombi.Changes["POST /api/v1/Search/movie"].Body);
    }

    [Theory]
    [InlineData("popular")]
    [InlineData("Trending")]
    [InlineData("MostWatched")]
    public async Task Words_ombi_uses_for_its_own_lists_still_search(string query)
    {
        await SetUpAsync();
        var (alice, _) = await UserAsync(username: "alice");
        using (alice)
        {
            var (status, body) = await GetAsync(alice, OmbiEndpoints.SearchPath + "?q=" + query);

            Assert.Equal(HttpStatusCode.OK, status);
            var titles = JsonElement.Parse(body).GetProperty("results").EnumerateArray().Select(r => r.GetProperty("title").GetString()).ToList();
            Assert.Equal(["Ombi Movie", "Fresh Ombi Movie"], titles);
        }

        // Movies go in the body; the series route would answer with its own list, so it isn't asked.
        Assert.Equal(["POST /api/v1/Search/movie"], _ombi.Calls.Where(c => c.Contains("Search", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Co_admins_manage_movie_and_series_requests_through_ombis_own_calls()
    {
        await SetUpAsync();
        var (user, _) = await UserAsync(username: "alice");
        var (coAdmin, _) = await UserAsync(GroupLevels.CoAdmin);
        using (user)
        using (coAdmin)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await OverseerrWidgetTests.PostAsync(user, OmbiEndpoints.ManagePath, new { action = "approve", type = "movie", id = "21" })).Status);
            (await CompatCalls.PutAsync(user, ListPath + "/tv/31/deny", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
            Assert.Empty(_ombi.Changes);

            Assert.Equal(HttpStatusCode.OK, (await OverseerrWidgetTests.PostAsync(coAdmin, OmbiEndpoints.ManagePath, new { action = "approve", type = "movie", id = "21" })).Status);
            (await CompatCalls.PutAsync(coAdmin, ListPath + "/tv/31/deny", new { })).AssertSuccess("Declined");
            (await CompatCalls.PostAsync(coAdmin, ListPath + "/movie/22/unavailable", new { })).AssertSuccess("Marked unavailable");
            (await CompatCalls.DeleteAsync(coAdmin, ListPath + "/tv/32")).AssertSuccess("Deleted");

            Assert.Equal("{\"id\":21}", _ombi.Changes["POST /api/v1/Request/movie/approve"].Body);
            Assert.Equal("{\"id\":31,\"reason\":\"\"}", _ombi.Changes["PUT /api/v1/Request/tv/deny"].Body);
            Assert.Contains("POST /api/v1/Request/movie/unavailable", _ombi.Changes.Keys);
            Assert.Contains("DELETE /api/v1/Request/tv/child/32", _ombi.Changes.Keys);
            Assert.Single(await _factory.AuditAsync("homepage.request.delete"));
            (await CompatCalls.PostAsync(coAdmin, ListPath + "/movie/77/approve", new { })).AssertError(HttpStatusCode.Conflict, "Request does not exist");
        }
    }

    [Fact]
    public async Task The_compat_list_never_passes_ombis_objects_on()
    {
        await SetUpAsync();
        var (coAdmin, _) = await UserAsync(GroupLevels.CoAdmin);
        using (coAdmin)
        {
            var result = await CompatCalls.GetAsync(coAdmin, ListPath + "/tv");

            result.AssertSuccess(null);
            var items = result.Data.GetProperty("content").EnumerateArray().ToList();
            Assert.Equal([32, 31], items.Select(i => i.GetProperty("id").GetInt32()));
            Assert.Equal(300, items[0].GetProperty("tvDbId").GetInt32());
            Assert.Equal("bob", items[0].GetProperty("requestedUser").GetString());
            Assert.Equal(2, result.Data.GetProperty("total").GetInt32());
            AssertNoSecrets(result.Data.GetRawText());
        }
    }

    [Fact]
    public async Task An_unreadable_or_unreachable_ombi_is_a_failed_request()
    {
        _ombi.RawMovies = """[{"id":1,"id":2}]""";
        await SetUpAsync();
        var (user, _) = await UserAsync();
        using (user)
        {
            Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, DataPath)).Status);
            (await CompatCalls.GetAsync(user, ListPath)).AssertError(HttpStatusCode.InternalServerError, HomepageEndpoints.CompatFailureMessage);

            _ombi.Down = true;
            var (status, body) = await GetAsync(user, DataPath);
            Assert.Equal(HttpStatusCode.BadGateway, status);
            Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
            Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Only_admins_move_the_key_and_it_needs_typing_again_for_a_new_address()
    {
        await SetUpAsync();
        var (admin, adminCaller) = await UserAsync(GroupLevels.Admin);
        var (coAdmin, coAdminCaller) = await UserAsync(GroupLevels.CoAdmin);
        using (admin)
        using (coAdmin)
        {
            var (pageStatus, page) = await GetAsync(coAdmin, "/admin/homepage/ombi");
            Assert.Equal(HttpStatusCode.OK, pageStatus);
            Assert.Contains("Only Admins can change", page, StringComparison.Ordinal);
            AssertNoSecrets(page);

            await using var scope = _factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var store = services.GetRequiredService<SettingsStore>();
            var secrets = services.GetRequiredService<SecretStore>();

            // A Co-Admin's URL, certificate and key changes are ignored; their list options are saved.
            Assert.Null(await OmbiAdmin.SaveAsync(services, coAdminCaller, Settings(s => { s.Url = "http://evil.test"; s.DisableCertCheck = true; s.Limit = 10; }), "planted", Cancel));
            var saved = await store.GetAsync<OmbiSettings>(OmbiSettings.Section, Cancel);
            Assert.Equal((FakeOmbi.BaseUrl, false, 10), (saved.Url, saved.DisableCertCheck, saved.Limit));
            Assert.Equal(FakeOmbi.ApiKey, await secrets.GetAsync(OmbiSettings.ApiKeySecret, Cancel));
            Assert.Equal((true, "Connected. Ombi has 2 movie request(s)."), await OmbiAdmin.TestAsync(services, coAdminCaller, Settings(s => s.Url = "http://evil.test"), SecretStore.Masked, Cancel));

            Assert.Equal(OmbiAdmin.ReenterKey, (await OmbiAdmin.SaveAsync(services, adminCaller, Settings(s => s.Url = "http://moved.test"), SecretStore.Masked, Cancel))?.Message);
            // A padded mask is still the mask, not a new key.
            Assert.Equal(OmbiAdmin.ReenterKey, (await OmbiAdmin.SaveAsync(services, adminCaller, Settings(s => s.Url = "http://moved.test"), " ***Secure*** ", Cancel))?.Message);
            Assert.Equal(OmbiAdmin.ReenterKey, (await OmbiAdmin.TestAsync(services, adminCaller, Settings(s => s.DisableCertCheck = true), "\t***Secure***\n", Cancel)).Message);
            Assert.Equal(OmbiAdmin.ReenterKey, (await OmbiAdmin.SaveAsync(services, adminCaller, Settings(s => s.DisableCertCheck = true), null, Cancel))?.Message);
            Assert.Equal(OmbiAdmin.ReenterKey, (await OmbiAdmin.TestAsync(services, adminCaller, Settings(s => s.Url = "http://moved.test"), SecretStore.Masked, Cancel)).Message);
            Assert.NotNull(await OmbiAdmin.SaveAsync(services, adminCaller, Settings(s => s.Url = "ftp://ombi.test"), "new-synthetic", Cancel));
            Assert.DoesNotContain(_ombi.Calls, c => c.Contains("moved", StringComparison.Ordinal));

            Assert.Null(await OmbiAdmin.SaveAsync(services, adminCaller, Settings(s => s.Url = "http://moved.test"), "new-synthetic", Cancel));
            Assert.Equal("new-synthetic", await secrets.GetAsync(OmbiSettings.ApiKeySecret, Cancel));
            Assert.Equal(2, (await _factory.AuditAsync("homepage.update")).Count);
        }
    }

    [Fact]
    public async Task The_compat_test_route_checks_the_saved_settings()
    {
        await SetUpAsync();
        var (coAdmin, _) = await UserAsync(GroupLevels.CoAdmin);
        using (coAdmin)
        {
            (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/ombi", new { })).AssertSuccess("API Connection succeeded");
        }
    }
}
