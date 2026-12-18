using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Overseerr;
using HomePort.Web.Homepage.Widgets.Requests;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Requests;

public sealed class OverseerrWidgetTests : IDisposable
{
    private const string DataPath = "/homepage/data/overseerr";
    private const string ListPath = "/api/v2/homepage/overseerr/requests";

    private readonly FakeSeerr _seerr = new();
    private readonly SaveAfterSectionRead _saveMeanwhile = new();
    private readonly HomePortFactory _factory;

    // Read when the app is first used, so a test may change them before its first request.
    private TimeSpan _requestTimeout = TimeSpan.FromSeconds(2);
    private OverseerrTitles _titles = new() { Deadline = TimeSpan.FromSeconds(1) };

    public OverseerrWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = _requestTimeout);
                services.AddSingleton(_ => _titles);
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(_saveMeanwhile));
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(OverseerrSource.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _seerr);
                }
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _seerr.Dispose();
    }

    private async Task SetUpAsync(OverseerrSettings? options = null, bool enabled = true, int groupId = GroupLevels.User, string? apiKey = FakeSeerr.ApiKey, string url = FakeSeerr.BaseUrl)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = OverseerrWidget.TypeId, Enabled = enabled, Order = 39, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(SeerrSsoSettings.Section, new SeerrSsoSettings { Url = url }, Cancel);
        await store.SaveAsync(OverseerrSettings.Section, options ?? new OverseerrSettings { RequestGroupId = GroupLevels.User }, Cancel);
        if (apiKey is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(SeerrSsoSettings.ApiKeySecret, apiKey, Cancel);
        }
    }

    /// <summary>
    /// A signed-in client; with <paramref name="email"/> or <paramref name="username"/>, an account whose identifiers
    /// HomePort vouches for.
    /// </summary>
    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User, string? email = null, string? username = null)
    {
        var user = await _factory.AddUserAsync(username ?? CompatCalls.Unique("seerr"), groupId);
        if (email is not null || username is not null)
        {
            await _factory.UpdateAsync(async db =>
            {
                var row = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
                row.Email = email;
                row.IdentifiersTrusted = true;
                await db.SaveChangesAsync(Cancel);
            });
        }

        return await _factory.SignedInClientAsync(user);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetHomepageDataAsync(new Uri(path, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    internal static async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient client, string path, object body, string? origin = null, bool header = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        if (header)
        {
            request.Headers.Add(HomepageEndpoints.RequestHeader, "1");
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        using var response = await client.SendAsync(request, Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(FakeSeerr.ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("@example.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-plex-token", text, StringComparison.Ordinal);
    }

    private static List<JsonElement> Rows(string body) => [.. JsonElement.Parse(body).GetProperty("requests").EnumerateArray()];

    [Fact]
    public void The_widget_is_registered_with_organizrs_keys()
    {
        var widget = Assert.Single(HomepageWidgets.Discover().All, w => w.Type == "overseerr");

        Assert.Equal("homepageOverseerrEnabled", widget.EnabledKey);
        Assert.Equal(OverseerrSettings.Section, widget.SettingsSection);
        Assert.Equal(39, widget.Attribute.Order);
        Assert.Equal("js/widgets/requests.js", widget.Attribute.Script);
    }

    [Fact]
    public async Task The_homepage_renders_the_card_and_its_script()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        await SetUpAsync(new OverseerrSettings { RefreshMs = 15_000 });
        using var user = await UserAsync();

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("data-hp-widget=\"overseerr\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"15000\"", page, StringComparison.Ordinal);
        Assert.Contains("js/widgets/requests", page, StringComparison.Ordinal);
        AssertNoSecrets(page);
        Assert.Empty(_seerr.Calls);
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_seerr()
    {
        using var guest = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.Conflict, (await GetAsync(guest, DataPath)).Status);
        (await CompatCalls.GetAsync(guest, ListPath)).AssertError(HttpStatusCode.Conflict, "homepageOverseerrEnabled module is not enabled");

        await SetUpAsync(groupId: GroupLevels.PowerUser, apiKey: null, url: string.Empty);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(guest, DataPath)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, ListPath)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        (await CompatCalls.GetAsync(power, ListPath)).AssertError(HttpStatusCode.UnprocessableEntity, "overseerrURL was not supplied");

        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(SeerrSsoSettings.Section, new SeerrSsoSettings { Url = FakeSeerr.BaseUrl }, Cancel);
        });
        (await CompatCalls.GetAsync(power, ListPath)).AssertError(HttpStatusCode.UnprocessableEntity, "overseerrToken was not supplied");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GetAsync(power, DataPath)).Status);
        Assert.Empty(_seerr.Calls);
    }

    [Fact]
    public async Task The_card_names_the_requests_and_only_managers_see_who_asked()
    {
        await SetUpAsync();
        using var user = await UserAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var (status, body) = await GetAsync(user, DataPath);
        var (_, managerBody) = await GetAsync(coAdmin, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        // Not matched to a Seerr account, so no search box; Co-Admins get one either way.
        Assert.False(data.GetProperty("canRequest").GetBoolean());
        Assert.True(JsonElement.Parse(managerBody).GetProperty("canRequest").GetBoolean());
        Assert.False(data.GetProperty("canManage").GetBoolean());
        var rows = Rows(body);
        Assert.Equal(["Synthetic Movie One", "Synthetic Series", "Declined Movie"], rows.Select(r => r.GetProperty("title").GetString()));
        Assert.Equal(["Pending approval", "Available", "Declined"], rows.Select(r => r.GetProperty("status").GetString()));
        Assert.Equal(["2021", "2019", "2020"], rows.Select(r => r.GetProperty("year").GetString()));
        Assert.All(rows, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("requestedBy").ValueKind));
        Assert.All(rows, r => Assert.False(r.GetProperty("canApprove").GetBoolean()));
        AssertNoSecrets(body);

        var managerRows = Rows(managerBody);
        Assert.Equal(["Alice A", "Bob B", "Alice A"], managerRows.Select(r => r.GetProperty("requestedBy").GetString()));
        Assert.Equal([true, false, false], managerRows.Select(r => r.GetProperty("canApprove").GetBoolean()));
        AssertNoSecrets(managerBody);

        // Titles are looked up once per server and kept.
        Assert.Equal(1, _seerr.Calls.Count(c => c == "GET /api/v1/movie/100"));
    }

    [Fact]
    public async Task The_filters_leave_out_what_the_settings_hide()
    {
        await SetUpAsync(new OverseerrSettings { DefaultFilterAvailable = false, DefaultFilterDenied = false });
        using var user = await UserAsync();

        var (_, body) = await GetAsync(user, DataPath);

        Assert.Equal(["Synthetic Movie One"], Rows(body).Select(r => r.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task A_limited_list_shows_only_the_callers_own_requests_and_fails_closed()
    {
        // An older Seerr that ignores requestedBy: HomePort filters again itself.
        _seerr.IgnoreRequestedBy = true;
        await SetUpAsync(new OverseerrSettings { LimitUser = true });
        using var alice = await UserAsync(email: "ALICE@example.test");
        using var stranger = await UserAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var (_, aliceBody) = await GetAsync(alice, DataPath);
        Assert.Equal(["Synthetic Movie One", "Declined Movie"], Rows(aliceBody).Select(r => r.GetProperty("title").GetString()));
        Assert.All(Rows(aliceBody), r => Assert.Equal("You", r.GetProperty("requestedBy").GetString()));
        Assert.Contains("GET /api/v1/request?take=100&skip=0&filter=all&sort=added&mediaType=all&requestedBy=2", _seerr.Calls);

        var lists = _seerr.ListCalls;
        var (status, strangerBody) = await GetAsync(stranger, DataPath);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(Rows(strangerBody));
        Assert.Equal(OverseerrSource.Unlinked, JsonElement.Parse(strangerBody).GetProperty("notice").GetString());
        Assert.Equal(lists, _seerr.ListCalls);

        var compat = await CompatCalls.GetAsync(stranger, ListPath);
        compat.AssertSuccess(OverseerrSource.Unlinked);
        Assert.Empty(compat.Data.GetProperty("content").EnumerateArray());

        Assert.Equal(3, Rows((await GetAsync(coAdmin, DataPath)).Body).Count);
    }

    [Fact]
    public async Task Ambiguous_accounts_are_no_match()
    {
        _seerr.Users.Add(FakeSeerr.User(4, "other@example.test", "Another Alice", FakeSeerr.Jellyfin, ("jellyfinUsername", "alice")));
        await SetUpAsync(new OverseerrSettings { LimitUser = true });
        await using var scope = _factory.Services.CreateAsyncScope();
        var connection = OverseerrSource.Connect(scope.ServiceProvider, new SeerrSsoSettings { Url = FakeSeerr.BaseUrl }, FakeSeerr.ApiKey, new OverseerrSettings());
        var byName = new RequestCaller(new CurrentUser(5, "alice", GroupLevels.User, null), "alice", null);
        var byEmail = new RequestCaller(new CurrentUser(5, "alice", GroupLevels.User, null), "alice", "alice@example.test");

        Assert.Null(await OverseerrSource.AccountAsync(connection, byName, Cancel));
        Assert.Equal(2, await OverseerrSource.AccountAsync(connection, byEmail, Cancel));
    }

    [Fact]
    public async Task Only_what_seerr_accounts_cant_set_themselves_matches()
    {
        // Local and Jellyfin accounts set their own email and username in Seerr: these claim Carol's address and name,
        // and Alice's name, which must neither match them nor make Alice's real (Plex) account ambiguous.
        _seerr.Users.Add(FakeSeerr.User(5, "carol@example.test", "Carol?", FakeSeerr.Local, ("username", "carol")));
        _seerr.Users.Add(FakeSeerr.User(6, "dave@example.test", "Dave?", FakeSeerr.Jellyfin, ("username", "alice"), ("jellyfinUsername", "mallory")));
        await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var connection = OverseerrSource.Connect(scope.ServiceProvider, new SeerrSsoSettings { Url = FakeSeerr.BaseUrl }, FakeSeerr.ApiKey, new OverseerrSettings());
        RequestCaller Caller(string name, string? email) => new(new CurrentUser(9, name, GroupLevels.User, null), name, email);

        Assert.Null(await OverseerrSource.AccountAsync(connection, Caller("carol", "carol@example.test"), Cancel));
        Assert.Null(await OverseerrSource.AccountAsync(connection, Caller("dave", "dave@example.test"), Cancel));
        Assert.Equal(2, await OverseerrSource.AccountAsync(connection, Caller("alice", null), Cancel));
        Assert.Equal(6, await OverseerrSource.AccountAsync(connection, Caller("mallory", null), Cancel));
        Assert.Equal(3, await OverseerrSource.AccountAsync(connection, Caller("bob", "nobody@example.test"), Cancel));

        using var carol = await UserAsync(email: "carol@example.test", username: "carol");
        var request = await PostAsync(carol, OverseerrEndpoints.RequestPath, new { type = "movie", id = "400" });
        Assert.Equal(HttpStatusCode.Forbidden, request.Status);
        Assert.Empty(_seerr.Created);
    }

    [Fact]
    public async Task With_a_4k_server_preferred_search_shows_4k_availability()
    {
        _seerr.Has4k = true;
        await SetUpAsync(new OverseerrSettings { Prefer4k = true, RequestGroupId = GroupLevels.User });
        using var alice = await UserAsync(email: "alice@example.test");

        var (_, body) = await GetAsync(alice, OverseerrEndpoints.SearchPath + "?q=synthetic");

        // Only the HD copy exists, and a request from here would ask for 4K, so it can be requested.
        var results = JsonElement.Parse(body).GetProperty("results").EnumerateArray().ToList();
        Assert.Equal([true, true, true], results.Select(r => r.GetProperty("canRequest").GetBoolean()));
        Assert.Equal(1, _seerr.Calls.Count(c => c == "GET /api/v1/service/radarr"));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(alice, OverseerrEndpoints.RequestPath, new { type = "movie", id = "500" })).Status);
        Assert.True(JsonElement.Parse(_seerr.Bodies["POST /api/v1/request"]).GetProperty("is4k").GetBoolean());
    }

    [Fact]
    public async Task The_card_offers_requesting_only_to_people_with_a_seerr_account_or_co_admins()
    {
        await SetUpAsync();
        using var alice = await UserAsync(email: "alice@example.test");
        using var unmatched = await UserAsync(email: "nobody@example.test", username: "nobody");

        Assert.True(JsonElement.Parse((await GetAsync(alice, DataPath)).Body).GetProperty("canRequest").GetBoolean());
        Assert.False(JsonElement.Parse((await GetAsync(unmatched, DataPath)).Body).GetProperty("canRequest").GetBoolean());
    }

    [Fact]
    public async Task A_cross_site_card_load_never_reaches_seerr()
    {
        await SetUpAsync();
        using var user = await UserAsync(email: "alice@example.test");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataPath, UriKind.Relative));
        request.Headers.Add(HomepageEndpoints.RequestHeader, "1");
        request.Headers.Add("Origin", "https://evil.example");

        using var response = await user.SendAsync(request, Cancel);
        var data = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RequestCard.OpenTheHomepage, data.GetProperty("notice").GetString());
        Assert.Empty(data.GetProperty("requests").EnumerateArray());
        Assert.Empty(_seerr.Calls);
    }

    [Fact]
    public async Task A_seerr_ignoring_requested_by_never_reveals_everyones_count_through_a_page_of_own_requests()
    {
        // Alice's request is the newest, so limit 1 at offset 0 gives a page holding only hers.
        _seerr.IgnoreRequestedBy = true;
        _seerr.RequestList = [.. Enumerable.Range(1, 30).Select(i =>
            (System.Text.Json.Nodes.JsonNode)FakeSeerr.Request(2000 + i, 1, "movie", 100, 501, 2, i is 1 or 7 ? 2 : 3, "2026-12-01T10:00:00.000Z"))];
        await SetUpAsync(new OverseerrSettings { LimitUser = true });
        using var alice = await UserAsync(email: "alice@example.test");

        var result = await CompatCalls.GetAsync(alice, ListPath + "/all/1/0");

        Assert.Equal(2, result.Data.GetProperty("total").GetInt32());
        Assert.Equal(2001, Assert.Single(result.Data.GetProperty("content").EnumerateArray()).GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task A_media_type_list_is_paged_and_counted_by_homeport_when_seerr_ignores_the_filter()
    {
        // The newest request is a movie, so a page of one looks filtered although Seerr ignored mediaType.
        _seerr.IgnoreRequestedBy = true;
        await SetUpAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var first = await CompatCalls.GetAsync(coAdmin, ListPath + "/movie/1/0");
        var second = await CompatCalls.GetAsync(coAdmin, ListPath + "/movie/1/1");

        Assert.Equal((2, 11), (first.Data.GetProperty("total").GetInt32(), Assert.Single(first.Data.GetProperty("content").EnumerateArray()).GetProperty("id").GetInt32()));
        Assert.Equal((2, 13), (second.Data.GetProperty("total").GetInt32(), Assert.Single(second.Data.GetProperty("content").EnumerateArray()).GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task A_requester_named_only_by_an_email_is_never_shown_by_it()
    {
        var request = FakeSeerr.Request(14, 1, "movie", 100, 501, 2, 3, "2026-12-10T10:00:00.000Z");
        request["requestedBy"] = FakeSeerr.User(7, "eve@example.test", "eve@example.test", FakeSeerr.Local);
        _seerr.RequestList.Insert(0, request);
        await SetUpAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var (_, body) = await GetAsync(coAdmin, DataPath);
        var compat = await CompatCalls.GetAsync(coAdmin, ListPath);

        Assert.Equal(SeerrClient.UnnamedUser, Rows(body)[0].GetProperty("requestedBy").GetString());
        Assert.Equal(SeerrClient.UnnamedUser, compat.Data.GetProperty("content")[0].GetProperty("requestedBy").GetProperty("displayName").GetString());
        AssertNoSecrets(body + compat.Data.GetRawText());
    }

    [Fact]
    public async Task Stalled_title_lookups_share_one_deadline_and_leave_rows_unnamed()
    {
        _seerr.StallTitles = true;
        _seerr.RequestList = [.. Enumerable.Range(1, 9).Select(i =>
            (System.Text.Json.Nodes.JsonNode)FakeSeerr.Request(3000 + i, 1, "movie", 700 + i, 501, 2, 2, "2026-12-01T10:00:00.000Z"))];
        // Only the deadline can end the stalled lookups: it runs on timers the test fires, and each request's own
        // timeout is far away. No wall-clock thresholds, so a busy machine can't fail this.
        var timers = new ManualTimers();
        _titles = new OverseerrTitles { Deadline = TimeSpan.FromSeconds(10), Time = timers };
        _requestTimeout = TimeSpan.FromMinutes(5);
        await SetUpAsync();
        using var user = await UserAsync();
        int TitleLookups()
        {
            lock (_seerr.Calls)
            {
                return _seerr.Calls.Count(call => call.StartsWith("GET /api/v1/movie/", StringComparison.Ordinal));
            }
        }

        var card = GetAsync(user, DataPath);
        // Four at a time: the first four are sent and stall; the other five wait for a slot.
        for (var waited = 0; TitleLookups() < 4 && waited < 3000; waited++)
        {
            await Task.Delay(10, Cancel);
        }

        Assert.Equal(4, TitleLookups());
        Assert.False(card.IsCompleted);
        // One deadline for all nine: firing it once ends the stalled four and the five still waiting.
        Assert.Equal(1, timers.Count);
        timers.FireAll();
        var (status, body) = await card.WaitAsync(TimeSpan.FromSeconds(60), Cancel);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.All(Rows(body), r => Assert.Equal("Unknown title", r.GetProperty("title").GetString()));
        Assert.Equal(9, Rows(body).Count);
    }

    /// <summary>A clock whose timers only fire when the test says so.</summary>
    private sealed class ManualTimers : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];

        public int Count
        {
            get
            {
                lock (_timers)
                {
                    return _timers.Count;
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void FireAll()
        {
            ManualTimer[] timers;
            lock (_timers)
            {
                timers = [.. _timers];
            }

            foreach (var timer in timers)
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

            public void Fire()
            {
                if (!_disposed)
                {
                    callback(state);
                }
            }

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Own_request_lists_page_and_count_only_the_callers_requests(bool olderSeerr)
    {
        _seerr.IgnoreRequestedBy = olderSeerr;
        // 85 requests, every eighth Bob's: Alice has 75 of them, spread among his.
        _seerr.RequestList = [.. Enumerable.Range(1, 85).Select(i =>
            (System.Text.Json.Nodes.JsonNode)FakeSeerr.Request(1000 + i, 1, "movie", 100, 501, 2, i % 8 == 0 ? 3 : 2, "2026-12-01T10:00:00.000Z"))];
        await SetUpAsync(new OverseerrSettings { LimitUser = true });
        using var alice = await UserAsync(email: "alice@example.test");

        var first = await CompatCalls.GetAsync(alice, ListPath + "/all/50");
        var second = await CompatCalls.GetAsync(alice, ListPath + "/all/50/50");
        var beyond = await CompatCalls.GetAsync(alice, ListPath + "/all/50/500");

        Assert.Equal((75, 50), (first.Data.GetProperty("total").GetInt32(), first.Data.GetProperty("content").GetArrayLength()));
        Assert.Equal((75, 25), (second.Data.GetProperty("total").GetInt32(), second.Data.GetProperty("content").GetArrayLength()));
        Assert.Equal((75, 0), (beyond.Data.GetProperty("total").GetInt32(), beyond.Data.GetProperty("content").GetArrayLength()));
        var ids = first.Data.GetProperty("content").EnumerateArray().Concat(second.Data.GetProperty("content").EnumerateArray()).Select(i => i.GetProperty("id").GetInt32()).ToList();
        Assert.Equal(Enumerable.Range(1, 85).Where(i => i % 8 != 0).Select(i => 1000 + i), ids);
    }

    [Fact]
    public async Task A_name_that_repeats_beyond_the_first_page_of_accounts_is_no_match()
    {
        foreach (var i in Enumerable.Range(10, 150))
        {
            _seerr.Users.Add(FakeSeerr.User(i, $"u{i}@example.test", $"U{i}", FakeSeerr.Plex, ("plexUsername", $"u{i}")));
        }

        _seerr.Users.Add(FakeSeerr.User(200, "late@example.test", "Late Alice", FakeSeerr.Jellyfin, ("jellyfinUsername", "alice")));
        await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var connection = OverseerrSource.Connect(scope.ServiceProvider, new SeerrSsoSettings { Url = FakeSeerr.BaseUrl }, FakeSeerr.ApiKey, new OverseerrSettings());
        RequestCaller Caller(string name, string? email) => new(new CurrentUser(9, name, GroupLevels.User, null), name, email);

        Assert.Null(await OverseerrSource.AccountAsync(connection, Caller("alice", null), Cancel));
        Assert.Equal(2, await OverseerrSource.AccountAsync(connection, Caller("alice2", "alice@example.test"), Cancel));
        Assert.Contains("GET /api/v1/user?take=100&skip=100", _seerr.Calls);

        // A server that ignores skip never gives the whole list, so nobody matches.
        _seerr.IgnoreUserSkip = true;
        var again = OverseerrSource.Connect(scope.ServiceProvider, new SeerrSsoSettings { Url = FakeSeerr.BaseUrl }, FakeSeerr.ApiKey, new OverseerrSettings());
        Assert.Null(await OverseerrSource.AccountAsync(again, Caller("alice2", "alice@example.test"), Cancel));
    }

    [Fact]
    public async Task A_search_is_allowed_and_sent_with_one_settings_snapshot()
    {
        await SetUpAsync();
        using var alice = await UserAsync(email: "alice@example.test");
        // An admin saves another key right after the request read the widget's options (and its request group).
        _saveMeanwhile.Arm(OverseerrSettings.Section, async () =>
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(SeerrSsoSettings.ApiKeySecret, "synthetic-moved-key", CancellationToken.None);
        });

        var (status, _) = await GetAsync(alice, OverseerrEndpoints.SearchPath + "?q=synthetic");
        await _saveMeanwhile.Saved!;

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(_seerr.Calls, call => call.StartsWith("GET /api/v1/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Searching_and_requesting_go_to_seerr_as_the_callers_own_account()
    {
        await SetUpAsync(new OverseerrSettings { RequestGroupId = GroupLevels.User, TvDefault = "last", Prefer4k = true });
        using var alice = await UserAsync(email: "alice@example.test");

        var (status, body) = await GetAsync(alice, OverseerrEndpoints.SearchPath + "?q=synthetic");
        Assert.True(JsonElement.Parse((await GetAsync(alice, DataPath)).Body).GetProperty("canRequest").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, status);
        var results = JsonElement.Parse(body).GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["Synthetic Movie One", "Fresh Movie", "HD Only Movie"], results.Select(r => r.GetProperty("title").GetString()));
        // No 4K server, so the HD copy counts: there's nothing to request for the HD-only title.
        Assert.Equal([false, true, false], results.Select(r => r.GetProperty("canRequest").GetBoolean()));
        Assert.Equal("Requested", results[0].GetProperty("status").GetString());

        var movie = await PostAsync(alice, OverseerrEndpoints.RequestPath, new { type = "movie", id = "400" });
        Assert.Equal(HttpStatusCode.OK, movie.Status);
        var sent = JsonElement.Parse(_seerr.Bodies["POST /api/v1/request"]);
        Assert.Equal(("movie", 400, false), (sent.GetProperty("mediaType").GetString(), sent.GetProperty("mediaId").GetInt32(), sent.GetProperty("is4k").GetBoolean()));
        Assert.False(sent.TryGetProperty("userId", out _));
        // Made as Alice's own account (X-API-User), so Seerr leaves it waiting for approval as it would for her.
        Assert.Equal((2, 1), Assert.Single(_seerr.Created));
        // Looking up accounts, titles and 4K servers stays the API key's own business.
        Assert.Contains("GET /api/v1/service/radarr", _seerr.Calls);
        Assert.Equal(["POST /api/v1/request"], _seerr.ActedAs);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(alice, OverseerrEndpoints.RequestPath, new { type = "tv", id = 200 })).Status);
        sent = JsonElement.Parse(_seerr.Bodies["POST /api/v1/request"]);
        Assert.Equal([3], sent.GetProperty("seasons").EnumerateArray().Select(s => s.GetInt32()));

        var again = await PostAsync(alice, OverseerrEndpoints.RequestPath, new { type = "movie", id = 999 });
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Equal(2, (await _factory.AuditAsync("homepage.request.create")).Count);
    }

    [Fact]
    public async Task Search_text_stays_in_the_query_string_and_dot_only_searches_are_refused()
    {
        await SetUpAsync();
        using var alice = await UserAsync(email: "alice@example.test");

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(alice, OverseerrEndpoints.SearchPath + "?q=" + Uri.EscapeDataString("a/../b&x=1"))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GetAsync(alice, OverseerrEndpoints.SearchPath + "?q=..")).Status);

        Assert.Equal(["GET /api/v1/search?query=a%2F..%2Fb%26x%3D1&page=1"], _seerr.Calls.Where(c => c.Contains("search", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task People_without_an_account_or_the_group_cant_request()
    {
        await SetUpAsync(new OverseerrSettings { RequestGroupId = GroupLevels.PowerUser });
        using var stranger = await UserAsync(GroupLevels.PowerUser);
        using var user = await UserAsync(email: "alice@example.test");

        var unlinked = await PostAsync(stranger, OverseerrEndpoints.RequestPath, new { type = "movie", id = "400" });
        var outside = await PostAsync(user, OverseerrEndpoints.RequestPath, new { type = "movie", id = "400" });
        var search = await GetAsync(user, OverseerrEndpoints.SearchPath + "?q=synthetic");
        var compat = await CompatCalls.PostAsync(user, ListPath + "/movie/400", new { });

        Assert.Equal(HttpStatusCode.Forbidden, unlinked.Status);
        Assert.Equal(OverseerrSource.CantRequest, JsonElement.Parse(unlinked.Body).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, outside.Status);
        Assert.Equal(HttpStatusCode.Forbidden, search.Status);
        compat.AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.False(_seerr.Bodies.ContainsKey("POST /api/v1/request"));
        Assert.DoesNotContain(_seerr.Calls, c => c.StartsWith("GET /api/v1/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Co_admins_without_an_account_request_as_the_api_key_in_4k_when_preferred()
    {
        _seerr.Has4k = true;
        await SetUpAsync(new OverseerrSettings { Prefer4k = true });
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var result = await CompatCalls.PostAsync(coAdmin, ListPath + "/tv/200/1,2", new { });

        result.AssertSuccess("Requested");
        var sent = JsonElement.Parse(_seerr.Bodies["POST /api/v1/request"]);
        Assert.False(sent.TryGetProperty("userId", out _));
        Assert.Equal((FakeSeerr.AdminId, 2), Assert.Single(_seerr.Created));
        Assert.Empty(_seerr.ActedAs);
        Assert.True(sent.GetProperty("is4k").GetBoolean());
        Assert.Equal([1, 2], sent.GetProperty("seasons").EnumerateArray().Select(s => s.GetInt32()));
        (await CompatCalls.PostAsync(coAdmin, ListPath + "/tv/200/x", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "seasons is invalid");
        (await CompatCalls.PostAsync(coAdmin, ListPath + "/music/200", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "type is invalid");
    }

    [Fact]
    public async Task The_card_routes_need_the_header_and_homeports_own_origin()
    {
        await SetUpAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var noHeader = await PostAsync(coAdmin, OverseerrEndpoints.ManagePath, new { action = "approve", id = "11" }, header: false);
        var crossSite = await PostAsync(coAdmin, OverseerrEndpoints.ManagePath, new { action = "approve", id = "11" }, origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.BadRequest, noHeader.Status);
        Assert.Equal(HttpStatusCode.Forbidden, crossSite.Status);
        Assert.Empty(_seerr.Calls);
    }

    [Fact]
    public async Task Only_co_admins_approve_decline_and_delete()
    {
        await SetUpAsync();
        using var user = await UserAsync(email: "alice@example.test");
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        var refused = await PostAsync(user, OverseerrEndpoints.ManagePath, new { action = "approve", id = "11" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal(RequestGate.ManagersOnly, JsonElement.Parse(refused.Body).GetProperty("error").GetString());
        (await CompatCalls.PostAsync(user, ListPath + "/movie/11/approve", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.Empty(_seerr.Calls);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(coAdmin, OverseerrEndpoints.ManagePath, new { action = "approve", id = "11" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(coAdmin, OverseerrEndpoints.ManagePath, new { action = "deny", id = 11 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(coAdmin, OverseerrEndpoints.ManagePath, new { action = "delete", id = "11" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(coAdmin, OverseerrEndpoints.ManagePath, new { action = "approve", id = "77" })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(coAdmin, OverseerrEndpoints.ManagePath, new { action = "explode", id = "11" })).Status);

        Assert.True(_seerr.Saw("POST /api/v1/request/11/approve"));
        Assert.True(_seerr.Saw("POST /api/v1/request/11/decline"));
        Assert.True(_seerr.Saw("DELETE /api/v1/request/11"));
        Assert.Single(await _factory.AuditAsync("homepage.request.approve"));
        Assert.Single(await _factory.AuditAsync("homepage.request.deny"));
    }

    [Fact]
    public async Task The_compat_routes_answer_organizrs_envelope_without_seerrs_objects()
    {
        await SetUpAsync();
        using var user = await UserAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        using var response = await coAdmin.GetAsync(new Uri(ListPath, UriKind.Relative), Cancel);
        Assert.Contains("private", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        var all = await CompatCalls.GetAsync(coAdmin, ListPath);
        all.AssertSuccess(null);
        var items = all.Data.GetProperty("content").EnumerateArray().ToList();
        Assert.Equal([11, 12, 13], items.Select(i => i.GetProperty("id").GetInt32()));
        Assert.Equal("Alice A", items[0].GetProperty("requestedBy").GetProperty("displayName").GetString());
        AssertNoSecrets(all.Data.GetRawText());

        var movies = await CompatCalls.GetAsync(user, ListPath + "/movie/1/1");
        var movieItems = movies.Data.GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(13, Assert.Single(movieItems).GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Null, movieItems[0].GetProperty("requestedBy").ValueKind);

        var metadata = await CompatCalls.GetAsync(user, "/api/v2/homepage/overseerr/metadata/tv/200");
        metadata.AssertSuccess(null);
        Assert.Equal("Synthetic Series", metadata.Data.GetProperty("title").GetString());
        Assert.Equal(4, metadata.Data.GetProperty("seasons").GetArrayLength());
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/overseerr/metadata/tv/555")).AssertError(HttpStatusCode.NotFound, "Media not found");
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/overseerr/metadata/book/1")).AssertError(HttpStatusCode.UnprocessableEntity, "type is invalid");

        (await CompatCalls.PostAsync(coAdmin, ListPath + "/movie/11/available", new { })).AssertSuccess("Marked available");
        (await CompatCalls.PostAsync(coAdmin, ListPath + "/movie/11/unavailable", new { })).AssertSuccess("Marked unavailable");
        (await CompatCalls.PutAsync(coAdmin, ListPath + "/movie/11/deny", new { })).AssertSuccess("Declined");
        (await CompatCalls.DeleteAsync(coAdmin, ListPath + "/movie/11")).AssertSuccess("Deleted");
        Assert.True(_seerr.Saw("POST /api/v1/media/501/available"));
        Assert.True(_seerr.Saw("POST /api/v1/media/501/unknown"));
        Assert.True(_seerr.Saw("POST /api/v1/request/11/decline"));
        Assert.True(_seerr.Saw("DELETE /api/v1/request/11"));
    }

    [Fact]
    public async Task Cross_site_browsers_never_make_homeport_call_seerr()
    {
        await SetUpAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var list = new HttpRequestMessage(HttpMethod.Get, new Uri(ListPath, UriKind.Relative));
        list.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var approve = new HttpRequestMessage(HttpMethod.Post, new Uri(ListPath + "/movie/11/approve", UriKind.Relative)) { Content = JsonContent.Create(new { }) };
        approve.Headers.Add("Origin", "https://evil.example");

        Assert.Equal(HttpStatusCode.Unauthorized, (await CompatCalls.SendAsync(coAdmin, list)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CompatCalls.SendAsync(coAdmin, approve)).Status);
        Assert.Empty(_seerr.Calls);
    }

    [Theory]
    [InlineData("""{"pageInfo":{"results":1},"results":[{"id":1,"id":2}]}""")]
    [InlineData("<html>not json</html>")]
    public async Task An_unreadable_answer_is_a_failed_request_not_a_crash(string raw)
    {
        _seerr.RawRequests = raw;
        await SetUpAsync();
        using var user = await UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, ListPath)).AssertError(HttpStatusCode.InternalServerError, HomepageEndpoints.CompatFailureMessage);
    }

    [Fact]
    public async Task An_unreachable_or_stalled_seerr_gives_502_without_leaking_the_error()
    {
        _seerr.Down = true;
        await SetUpAsync();
        using var user = await UserAsync(email: "alice@example.test");

        var (status, body) = await GetAsync(user, DataPath);
        var request = await PostAsync(user, OverseerrEndpoints.RequestPath, new { type = "movie", id = "400" });

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal(HttpStatusCode.BadGateway, request.Status);
        Assert.DoesNotContain("leaky-detail", body + request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));

        _seerr.Down = false;
        _seerr.Stall = true;
        var started = TimeProvider.System.GetTimestamp();
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, DataPath)).Status);
        Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task The_compat_test_route_is_for_co_admins()
    {
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/overseerr", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "Overseerr URL is not defined");

        await SetUpAsync(enabled: false);
        (await CompatCalls.PostAsync(user, "/api/v2/test/overseerr", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/overseerr", new { })).AssertSuccess("API Connection succeeded");

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(SeerrSsoSettings.ApiKeySecret, "wrong-synthetic-key", Cancel);
        }

        var refused = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/overseerr", new { });
        refused.AssertError(HttpStatusCode.InternalServerError, "Seerr refused the API key.");
    }

    [Fact]
    public async Task The_settings_page_saves_the_options_and_tests_the_saved_connection()
    {
        await SetUpAsync();
        var coAdmin = await _factory.AddUserAsync(CompatCalls.Unique("seerr"), GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(coAdmin);
        var (pageStatus, page) = await GetAsync(client, "/admin/homepage/overseerr");
        Assert.Equal(HttpStatusCode.OK, pageStatus);
        Assert.Contains("Seerr single sign-on", page, StringComparison.Ordinal);
        AssertNoSecrets(page);

        await using var scope = _factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var session = await services.GetRequiredService<HomePortDb>().Sessions.SingleAsync(s => s.UserId == coAdmin.Id, Cancel);
        var caller = new CurrentUser(coAdmin.Id, coAdmin.Username, GroupLevels.CoAdmin, session.Id);

        Assert.NotNull(await OverseerrAdmin.SaveAsync(services, caller, new OverseerrSettings { TvDefault = "middle" }, Cancel));
        Assert.NotNull(await OverseerrAdmin.SaveAsync(services, caller, new OverseerrSettings { Limit = 1000 }, Cancel));
        Assert.NotNull(await OverseerrAdmin.SaveAsync(services, caller, new OverseerrSettings { RequestGroupId = 77 }, Cancel));
        Assert.Null(await OverseerrAdmin.SaveAsync(services, caller, new OverseerrSettings { TvDefault = " First ", Limit = 20, LimitUser = true }, Cancel));
        var saved = await services.GetRequiredService<SettingsStore>().GetAsync<OverseerrSettings>(OverseerrSettings.Section, Cancel);
        Assert.Equal(("first", 20, true), (saved.TvDefault, saved.Limit, saved.LimitUser));

        var test = await OverseerrAdmin.TestAsync(services, caller, Cancel);
        Assert.Equal((true, "Connected. Seerr has 3 request(s)."), test);
        Assert.False((await OverseerrAdmin.TestAsync(services, caller with { SessionId = "gone" }, Cancel)).Ok);
    }
}
