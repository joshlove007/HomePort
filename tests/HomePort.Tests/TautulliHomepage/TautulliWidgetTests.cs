using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Plex;
using HomePort.Integrations.Tautulli;
using HomePort.Tests.PlexHomepage;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Tautulli;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.TautulliHomepage;

public sealed class TautulliWidgetTests : IDisposable
{
    private const string DataPath = "/homepage/data/tautulli";
    private const string CompatPath = "/api/v2/homepage/tautulli/data";

    private readonly FakeTautulli _tautulli = new();
    private readonly FakePlex _plex = new();
    private readonly ManualTimers _fetchTimers = new();
    private readonly HomePortFactory _factory;

    public TautulliWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(TautulliConnection.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _tautulli);
                    services.AddHttpClient(IntegrationHttp.ClientName("plex", tls)).ConfigurePrimaryHttpMessageHandler(() => _plex);
                }

                // Far beyond a fake's instant answer, so a busy machine can't turn one into a timeout; the stalled tests set their own.
                services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = _requestTimeout);

                // The shared fetches' own timeout runs on timers no test fires, so a stalled body can only be ended by the
                // client's request timeout.
                services.AddSingleton(provider => new TautulliFeed(_fetchTimers, provider.GetRequiredService<ILogger<TautulliFeed>>()));
            },
        };
    }

    private TimeSpan _requestTimeout = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _tautulli.Dispose();
        _plex.Dispose();
    }

    private static TautulliSettings Settings(Action<TautulliSettings>? change = null)
    {
        var settings = new TautulliSettings
        {
            Url = FakeTautulli.BaseUrl,
            LibraryGroupId = GroupLevels.User,
            ViewsGroupId = GroupLevels.User,
            MiscGroupId = GroupLevels.User,
            ViewingStatsExclude = "9",
            LibraryStatsExclude = "9",
        };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(TautulliSettings? settings = null, string? apiKey = FakeTautulli.ApiKey, bool enabled = true, int groupId = GroupLevels.User)
    {
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "tautulli", Enabled = enabled, Order = 21, RequiredGroupId = groupId });
            await db.SaveChangesAsync(Cancel);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(TautulliSettings.Section, settings ?? Settings(), Cancel);
        if (apiKey is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(TautulliSettings.ApiKeySecret, apiKey, Cancel);
        }
    }

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("tau"), groupId));

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetHomepageDataAsync(new Uri(path, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private static async Task<byte[]> ImageAsync(HttpClient client, string img)
    {
        // As the homepage's own <img> asks: only first-party requests may make HomePort call Tautulli.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri($"/api/v2/homepage/image?source=tautulli&img={Uri.EscapeDataString(img)}&height=300&width=200&key=tautulli", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(Cancel);
    }

    private void AssertNoKey(string text)
    {
        Assert.DoesNotContain(FakeTautulli.ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.Logs.Entries, entry => entry.Message.Contains(FakeTautulli.ApiKey, StringComparison.Ordinal));
    }

    [Fact]
    public void The_widget_is_registered_with_organizrs_keys()
    {
        var widget = Assert.Single(HomePort.Web.Homepage.HomepageWidgets.Discover().All, w => w.Type == "tautulli");

        Assert.Equal("homepageTautulliEnabled", widget.EnabledKey);
        Assert.Equal(TautulliSettings.Section, widget.SettingsSection);
        Assert.Equal("/admin/homepage/tautulli", widget.Attribute.SettingsPage);
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order()
    {
        using var guest = _factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageTautulliEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), apiKey: null, groupId: GroupLevels.PowerUser);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(guest, DataPath)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GetAsync(power, DataPath)).Status);
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "tautulliURL was not supplied");

        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(TautulliSettings.Section, Settings(), Cancel));
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "tautulliApikey was not supplied");
        Assert.Empty(_tautulli.Requests);
    }

    [Fact]
    public async Task The_card_shows_only_the_blocks_the_caller_may_see_without_excluded_libraries()
    {
        await SetUpAsync(Settings(s => { s.MiscGroupId = GroupLevels.CoAdmin; s.PopularTv = false; }));
        using var user = await UserAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var (status, body) = await GetAsync(user, DataPath);
        var (_, adminBody) = await GetAsync(coAdmin, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Tautulli", data.GetProperty("title").GetString());
        var libraries = data.GetProperty("libraries").EnumerateArray().ToList();
        Assert.Equal(["Films", "Series"], libraries.Select(l => l.GetProperty("name").GetString()));
        Assert.Equal("1,234 movies", libraries[0].GetProperty("counts").GetString());
        Assert.Equal("62 shows · 240 seasons · 3,745 episodes", libraries[1].GetProperty("counts").GetString());
        Assert.Equal("1 play", libraries[1].GetProperty("plays").GetString());
        var list = Assert.Single(data.GetProperty("lists").EnumerateArray());
        Assert.Equal("Most watched movies", list.GetProperty("title").GetString());
        var film = Assert.Single(list.GetProperty("rows").EnumerateArray());
        Assert.Equal("Synthetic Film", film.GetProperty("name").GetString());
        Assert.Equal("12 plays", film.GetProperty("detail").GetString());
        Assert.Equal("api/v2/homepage/image?source=tautulli&img=%2Flibrary%2Fmetadata%2F42%2Fthumb%2F9&height=300&width=200&key=tautulli",
            film.GetProperty("image").GetString());

        var adminLists = JsonElement.Parse(adminBody).GetProperty("lists").EnumerateArray().ToList();
        Assert.Equal(["Most watched movies", "Most active users", "Most active platforms"], adminLists.Select(l => l.GetProperty("title").GetString()));
        var alice = adminLists[1].GetProperty("rows")[0];
        Assert.Equal(("Alice", "1d 2h"), (alice.GetProperty("name").GetString(), alice.GetProperty("detail").GetString()));
        Assert.Equal(JsonValueKind.Null, alice.GetProperty("image").ValueKind);
        // Both viewers were served from one fetch, which asked for each stat by id: the platforms, which the fake's
        // own dashboard leaves out, still show because HomePort's switch says so.
        Assert.Equal(TautulliRows.Stats.Count, _tautulli.Count("get_home_stats"));
        Assert.All(_tautulli.Requests.Where(r => r.Contains("cmd=get_home_stats", StringComparison.Ordinal)),
            r => Assert.Contains("&stat_id=", r, StringComparison.Ordinal));
        AssertNoKey(body + adminBody);
    }

    [Fact]
    public async Task The_compat_route_returns_tautullis_rows_with_a_fixed_set_of_fields()
    {
        await SetUpAsync(Settings(s => { s.FriendlyName = false; s.Libraries = false; }));
        using var user = await UserAsync();
        using var response = await user.GetAsync(new Uri(CompatPath, UriKind.Relative), Cancel);

        var result = await CompatCalls.GetAsync(user, CompatPath);

        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true });
        result.AssertSuccess(null);
        var stats = result.Data.GetProperty("homestats").EnumerateArray().ToList();
        Assert.Equal(["top_movies", "popular_tv", "top_users", "top_platforms"], stats.Select(s => s.GetProperty("stat_id").GetString()));
        var film = Assert.Single(stats[0].GetProperty("rows").EnumerateArray());
        Assert.Equal(42, film.GetProperty("rating_key").GetInt32());
        Assert.False(film.TryGetProperty("guid", out _));
        var alice = stats[2].GetProperty("rows")[0];
        Assert.Equal("alice-viewer", alice.GetProperty("user").GetString());
        Assert.False(alice.TryGetProperty("user_thumb", out _));
        Assert.Empty(result.Data.GetProperty("libstats").EnumerateArray());
        var options = result.Data.GetProperty("options");
        Assert.False(options.GetProperty("libraries").GetBoolean());
        Assert.True(options.GetProperty("topMovies").GetBoolean());
        Assert.True(options.GetProperty("popularTV").GetBoolean());
        Assert.False(options.GetProperty("friendlyName").GetBoolean());
        AssertNoKey(result.Data.GetRawText());
    }

    [Fact]
    public async Task An_unreachable_tautulli_gives_502_and_500_without_leaking_the_error()
    {
        _tautulli.Down = true;
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        compat.AssertError(HttpStatusCode.InternalServerError, TautulliCompat.ConnectionError);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));
        // The failure is cached briefly, so the second request didn't call Tautulli again.
        Assert.Equal(TautulliRows.Stats.Count, _tautulli.Count("get_home_stats"));
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("""{"response":{"result":"success","data":{"not":"a list"}}}""")]
    [InlineData("""{"response":{"result":"error","message":"Invalid apikey","data":{}}}""")]
    [InlineData("""[1,2,3]""")]
    [InlineData("""{"response":{"result":"success","result":"success","data":[{"stat_id":"top_movies","rows":[{"title":{"x":1},"total_plays":"lots"}]}]}}""")]
    public async Task Unreadable_or_refused_answers_are_a_response_error_not_a_crash(string body)
    {
        _tautulli.Junk = body == "junk";
        _tautulli.RawBody = body == "junk" ? null : body;
        await SetUpAsync();
        using var user = await UserAsync();

        var card = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal(HttpStatusCode.BadGateway, card.Status);
        compat.AssertError(HttpStatusCode.Conflict, TautulliCompat.ResponseError);
    }

    [Fact]
    public void Odd_field_types_in_rows_are_read_as_missing()
    {
        var rows = JsonElement.Parse("""
            [{"stat_id":"top_movies","rows":[{"title":{"x":1},"total_plays":"7","section_id":1,"thumb":"https://elsewhere.example/a.jpg"},
                                              {"title":"Big","total_plays":1e300,"section_id":1,"thumb":"/library/metadata/1/thumb/../../x"}, "not a row"]}]
            """);
        var stats = new TautulliStats(TautulliOutcome.Ok, rows, JsonElement.Parse("[]"));

        var card = JsonSerializer.SerializeToElement(TautulliCard.Build(stats, Settings(), GroupLevels.User), JsonSerializerOptions.Web);

        var list = card.GetProperty("lists")[0].GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, list.Count);
        Assert.Equal(("", "7 plays"), (list[0].GetProperty("name").GetString(), list[0].GetProperty("detail").GetString()));
        Assert.Equal(JsonValueKind.Null, list[1].GetProperty("detail").ValueKind);
        Assert.All(list, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("image").ValueKind));
        Assert.Empty(TautulliRows.ImagePaths(stats, Settings(), GroupLevels.User));
    }

    [Fact]
    public async Task A_stalled_answer_times_out_as_unreachable()
    {
        _requestTimeout = IntegrationHttp.MinTimeout;
        _tautulli.Stall = true;
        await SetUpAsync();
        using var user = await UserAsync();

        // The bodies never end, and the shared fetch's own timeout never fires here (its timers are the test's, and the
        // test fires none), so answering at all means the client's request timeout gave up on them. The guard only
        // turns a client that stopped timing out body reads into a failure instead of a hang.
        var compat = await CompatCalls.GetAsync(user, CompatPath).WaitAsync(TimeSpan.FromMinutes(2), Cancel);

        compat.AssertError(HttpStatusCode.InternalServerError, TautulliCompat.ConnectionError);
        // A body read started and the timeout cancelled it; a body only dropped unread wouldn't prove reads are timed out.
        Assert.True(_tautulli.StalledReadsCancelled > 0, $"No stalled read was cancelled; {_tautulli.StallsDroppedUnread} bodies were dropped unread.");
        // The fetch's timeout was on those timers, not the system clock.
        Assert.True(_fetchTimers.Count > 0);
    }

    [Fact]
    public async Task The_image_proxy_only_fetches_artwork_of_rows_the_caller_receives()
    {
        await SetUpAsync(Settings(s => s.ViewsGroupId = GroupLevels.PowerUser));
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        Assert.Equal(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/42/thumb/9"));
        Assert.Equal(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/200/thumb/7"));
        // Everything the compat data hands out: art too, and rows six to ten, which only the compat data lists.
        Assert.Equal(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/200/art/3"));
        Assert.Equal(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/215/thumb/1"));
        Assert.Equal(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/219/thumb/1"));
        // Beyond the ten rows anyone receives, in an excluded library, not listed at all, not a Plex path, or for a
        // caller without the movie and TV lists.
        Assert.NotEqual(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/220/thumb/1"));
        Assert.NotEqual(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/44/thumb/1"));
        Assert.NotEqual(FakeTautulli.Jpeg, await ImageAsync(power, "/library/metadata/77/thumb/1"));
        Assert.NotEqual(FakeTautulli.Jpeg, await ImageAsync(power, "https://elsewhere.example/a.jpg"));
        Assert.NotEqual(FakeTautulli.Jpeg, await ImageAsync(user, "/library/metadata/42/thumb/9"));

        Assert.Equal(5, _tautulli.Count("pms_image_proxy"));
        Assert.Contains(_tautulli.Requests, r => r.Contains("cmd=pms_image_proxy&img=%2Flibrary%2Fmetadata%2F42%2Fthumb%2F9&width=200&height=300", StringComparison.Ordinal));
        AssertNoKey(string.Empty);
    }

    [Fact]
    public async Task The_names_route_is_for_co_admins()
    {
        await SetUpAsync();
        using var user = await UserAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/tautulli/names")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        var names = await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/tautulli/names");

        names.AssertSuccess(null);
        var only = Assert.Single(names.Data.EnumerateObject());
        Assert.Equal(("alice-viewer", "Alice"), (only.Name, only.Value.GetString()));
    }

    [Fact]
    public async Task The_compat_test_route_is_for_co_admins_and_skips_the_cache()
    {
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/tautulli", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "Tautulli URL is not defined");

        await SetUpAsync(enabled: false);
        (await CompatCalls.PostAsync(user, "/api/v2/test/tautulli", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/tautulli", new { })).AssertSuccess("API Connection succeeded");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/tautulli", new { })).AssertSuccess("API Connection succeeded");
        Assert.Equal(2 * TautulliRows.Stats.Count, _tautulli.Count("get_home_stats"));
    }

    [Fact]
    public void Each_stat_is_taken_from_its_own_answer()
    {
        JsonElement Parse(string json) => JsonElement.Parse(json);

        Assert.Single(TautulliFeed.StatOf(Parse("""{"stat_id":"top_tv","rows":[]}"""), "top_tv")!);
        Assert.Empty(TautulliFeed.StatOf(Parse("[]"), "top_tv")!);
        // A Tautulli that ignores stat_id answers with every stat: the one asked for is picked out.
        Assert.Equal("top_tv", TautulliRows.Text(Assert.Single(TautulliFeed.StatOf(Parse("""[{"stat_id":"top_movies"},{"stat_id":"top_tv"},1]"""), "top_tv")!), "stat_id"));
        Assert.Null(TautulliFeed.StatOf(Parse("""{"stat_id":"top_movies","rows":[]}"""), "top_tv"));
        Assert.Null(TautulliFeed.StatOf(Parse("\"top_tv\""), "top_tv"));
        Assert.Null(TautulliFeed.StatOf(null, "top_tv"));
    }

    [Fact]
    public async Task Plex_now_playing_uses_tautullis_friendly_names_when_switched_on()
    {
        // A generous wait: this test is about the names, not about how fast a loaded machine answers.
        _factory.Services.GetRequiredService<TautulliFeed>().NamesWait = TimeSpan.FromSeconds(30);
        await SetUpPlexWithNamesAsync();

        using var user = await UserAsync();
        var streams = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams");

        streams.AssertSuccess(null);
        Assert.Equal("Alice", streams.Data.GetProperty("content")[0].GetProperty("user").GetString());
        Assert.Equal(1, _tautulli.Count("get_users"));
        // Recently added has no users, so it never asks.
        await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/recent");
        Assert.Equal(1, _tautulli.Count("get_users"));
    }

    [Fact]
    public async Task Plex_shows_its_own_names_when_tautulli_stalls()
    {
        // Tautulli never finishes answering, so whatever the wait, the names can't arrive in time.
        _tautulli.Stall = true;
        _factory.Services.GetRequiredService<TautulliFeed>().NamesWait = TimeSpan.FromMilliseconds(100);
        await SetUpPlexWithNamesAsync();

        using var user = await UserAsync();
        var streams = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams");

        streams.AssertSuccess(null);
        Assert.Equal("alice-viewer", streams.Data.GetProperty("content")[0].GetProperty("user").GetString());
    }

    /// <summary>Tautulli set up (its card off) and Plex's now playing on with names and Tautulli's friendly names.</summary>
    private async Task SetUpPlexWithNamesAsync()
    {
        await SetUpAsync(enabled: false);
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "plex", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(PlexSettings.Section, new PlexSettings
            {
                Url = "http://plex.test:32400",
                Streams = true,
                StreamsGroupId = GroupLevels.User,
                ShowStreamNamesWithoutIp = true,
                ShowStreamNamesWithoutIpGroupId = GroupLevels.User,
                UseCustomStreamNames = true,
            }, Cancel);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PlexSettings.TokenSecret, FakePlex.Token, Cancel);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PlexSettings.MachineIdSecret, FakePlex.MachineId, Cancel);
    }

    [Fact]
    public async Task Plex_keeps_its_own_names_when_tautulli_is_down()
    {
        _tautulli.Down = true;
        await SetUpAsync(enabled: false);
        await using var scope = _factory.Services.CreateAsyncScope();

        var names = await TautulliNames.ForPlexAsync(scope.ServiceProvider, Cancel);

        Assert.Empty(names);
        Assert.Equal("alice-viewer", TautulliNames.Apply(names, "alice-viewer"));
    }

    [Fact]
    public async Task The_config_api_maps_the_keys_and_binds_the_key_to_the_url()
    {
        await SetUpAsync(Settings(s => s.Header = "Watch stats"));
        using var admin = await UserAsync(GroupLevels.Admin);

        var config = await CompatCalls.GetAsync(admin, "/api/v2/config");
        Assert.Equal(FakeTautulli.BaseUrl, config.Data.GetProperty("tautulliURL").GetString());
        Assert.Equal("***Secure***", config.Data.GetProperty("tautulliApikey").GetString());
        Assert.Equal("Watch stats", config.Data.GetProperty("tautulliHeader").GetString());
        Assert.Equal(60000, config.Data.GetProperty("homepageTautulliRefresh").GetInt32());
        Assert.True(config.Data.GetProperty("homepageTautulliEnabled").GetBoolean());

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { tautulliURL = "http://elsewhere.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send tautulliApikey again: with these changes it would go to another address or with a weaker certificate check.");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { tautulliURL = "http://elsewhere.test", tautulliApikey = "synthetic-new-key" }))
            .AssertSuccess("Config items updated");
        await using var scope = _factory.Services.CreateAsyncScope();
        var saved = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<TautulliSettings>(TautulliSettings.Section, Cancel);
        Assert.Equal(("http://elsewhere.test", "Watch stats"), (saved.Url, saved.Header));
        Assert.Equal("synthetic-new-key", await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(TautulliSettings.ApiKeySecret, Cancel));
    }

    [Fact]
    public async Task Co_admins_change_the_display_but_not_where_the_key_goes()
    {
        await SetUpAsync(Settings(s => s.SocksEnabled = true));
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        var form = Settings(s => { s.Url = "http://attacker.example"; s.DisableCertCheck = true; s.TopUsers = false; s.ViewingStatsExclude = " 4, 5 ,4"; });

        Assert.Null(await InScopeAsync(s => TautulliAdmin.SaveAsync(s, coAdmin, form, "stolen", Cancel)));
        var (refused, _) = await InScopeAsync(s => TautulliAdmin.TestAsync(s, coAdmin, form, SecretStore.Masked, Cancel));

        var stored = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<TautulliSettings>(TautulliSettings.Section, Cancel));
        Assert.Equal((FakeTautulli.BaseUrl, false, false, "4,5", true), (stored.Url, stored.DisableCertCheck, stored.TopUsers, stored.ViewingStatsExclude, stored.SocksEnabled));
        Assert.Equal(FakeTautulli.ApiKey, await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(TautulliSettings.ApiKeySecret, Cancel)));
        Assert.False(refused);
        Assert.Empty(_tautulli.Requests);
        Assert.Equal("Tautulli settings: viewingStatsExclude, topUsers", Assert.Single(await _factory.AuditAsync("homepage.tautulli.update")).Detail);
    }

    [Fact]
    public async Task Admins_must_type_the_key_again_to_send_it_elsewhere()
    {
        await SetUpAsync();
        var admin = await CallerAsync(GroupLevels.Admin);

        Assert.Equal(TautulliAdmin.ReenterKey,
            (await InScopeAsync(s => TautulliAdmin.SaveAsync(s, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel)))?.Message);
        Assert.Equal(TautulliAdmin.ReenterKey,
            (await InScopeAsync(s => TautulliAdmin.SaveAsync(s, admin, Settings(s => s.DisableCertCheck = true), null, Cancel)))?.Message);
        // A mask with spaces around it is still the mask, not a new key.
        Assert.Equal(TautulliAdmin.ReenterKey,
            (await InScopeAsync(s => TautulliAdmin.SaveAsync(s, admin, Settings(s => s.Url = "http://elsewhere.test"), $" {SecretStore.Masked} ", Cancel)))?.Message);
        Assert.Equal((false, TautulliAdmin.ReenterKey),
            await InScopeAsync(s => TautulliAdmin.TestAsync(s, admin, Settings(s => s.Url = "http://elsewhere.test"), $" {SecretStore.Masked}\t", Cancel)));
        Assert.Equal(FakeTautulli.BaseUrl, (await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<TautulliSettings>(TautulliSettings.Section, Cancel))).Url);
        Assert.Equal((false, TautulliAdmin.ReenterKey),
            await InScopeAsync(s => TautulliAdmin.TestAsync(s, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel)));
        Assert.NotNull(await InScopeAsync(s => TautulliAdmin.SaveAsync(s, admin, Settings(s => s.Url = "http://a.test,http://b.test"), "k", Cancel)));
        Assert.Empty(_tautulli.Requests);

        Assert.Equal((true, "Connected. Tautulli has 3 libraries."),
            await InScopeAsync(s => TautulliAdmin.TestAsync(s, admin, Settings(s => s.TopMovies = false), SecretStore.Masked, Cancel)));
        Assert.False((await InScopeAsync(s => TautulliAdmin.TestAsync(s, admin, Settings(), "wrong-synthetic-key", Cancel))).Ok);
        Assert.Null(await InScopeAsync(s => TautulliAdmin.SaveAsync(s, admin, Settings(s => s.Url = "http://elsewhere.test/"), "synthetic-new-key", Cancel)));
        Assert.Equal("synthetic-new-key", await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(TautulliSettings.ApiKeySecret, Cancel)));
    }

    [Fact]
    public async Task An_imported_url_list_saves_and_tests_unchanged_with_its_first_address()
    {
        await SetUpAsync(Settings(s => s.Url = $"{FakeTautulli.BaseUrl}, http://tautulli2.test:8181"), apiKey: $"{FakeTautulli.ApiKey},second-synthetic-key");
        var admin = await CallerAsync(GroupLevels.Admin);

        var form = TautulliAdmin.FormOf(await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<TautulliSettings>(TautulliSettings.Section, Cancel)));
        var test = await InScopeAsync(s => TautulliAdmin.TestAsync(s, admin, form, SecretStore.Masked, Cancel));

        Assert.Equal(FakeTautulli.BaseUrl, form.Url);
        Assert.Equal((true, "Connected. Tautulli has 3 libraries."), test);
        Assert.Null(await InScopeAsync(s => TautulliAdmin.SaveAsync(s, admin, form, SecretStore.Masked, Cancel)));
        Assert.Equal(FakeTautulli.BaseUrl, (await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<TautulliSettings>(TautulliSettings.Section, Cancel))).Url);
        Assert.Equal($"{FakeTautulli.ApiKey},second-synthetic-key", await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(TautulliSettings.ApiKeySecret, Cancel)));
    }

    [Fact]
    public async Task The_settings_page_says_the_other_addresses_of_an_imported_list_go_when_saved()
    {
        await SetUpAsync(Settings(s => s.Url = $"{FakeTautulli.BaseUrl}, http://tautulli2.test:8181,http://tautulli3.test:8181"));
        using var admin = await UserAsync(GroupLevels.Admin);

        var (status, page) = await GetAsync(admin, TautulliWidget.SettingsPagePath);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("listed 2 more servers. HomePort only uses the first", page, StringComparison.Ordinal);
        Assert.Contains($"value=\"{FakeTautulli.BaseUrl}\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("tautulli2.test", page, StringComparison.Ordinal);

        await SetUpAsync(Settings());
        Assert.DoesNotContain("more server", (await GetAsync(admin, TautulliWidget.SettingsPagePath)).Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(",http://t2:8181", 1)]
    [InlineData(" , http://t2:8181,,http://t3:8181", 2)]
    [InlineData("http://t1:8181,", 0)]
    [InlineData("http://t1:8181", 0)]
    [InlineData("", 0)]
    public void The_other_urls_note_counts_every_address_after_the_first_position(string stored, int others)
    {
        var note = TautulliAdmin.OtherUrlsNote(stored);

        switch (others)
        {
            case 0:
                Assert.Null(note);
                break;
            case 1:
                Assert.Contains("listed one more server", note, StringComparison.Ordinal);
                break;
            default:
                Assert.Contains($"listed {others} more servers", note, StringComparison.Ordinal);
                break;
        }
    }

    [Fact]
    public async Task The_settings_page_and_homepage_never_show_the_key()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        await SetUpAsync(Settings(s => s.RefreshMs = 30_000));
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();

        var (status, page) = await GetAsync(coAdmin, TautulliWidget.SettingsPagePath);
        var home = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Tautulli URL", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, TautulliWidget.SettingsPagePath)).Status);
        Assert.Contains("data-hp-widget=\"tautulli\"", home, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"30000\"", home, StringComparison.Ordinal);
        AssertNoKey(page + home);
    }

    private async Task<CurrentUser> CallerAsync(int groupId)
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("tau-admin"), groupId);
        (await _factory.SignedInClientAsync(user)).Dispose();
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }
}
