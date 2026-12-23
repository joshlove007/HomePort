using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Plex;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Plex;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.PlexHomepage;

public sealed class PlexWidgetTests : IDisposable
{
    private readonly PlexTestApp _app = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _app.Dispose();

    /// <summary>A homepage data route, as homepage.js calls it (with the homepage header unless <paramref name="homepageHeader"/> is false).</summary>
    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path, string? fetchSite = null, bool homepageHeader = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        if (homepageHeader)
        {
            request.Headers.Add(HomepageEndpoints.RequestHeader, "1");
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        using var response = await client.SendAsync(request, Cancel);
        if (homepageHeader)
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        }

        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task Now_playing_drops_excluded_and_libraryless_sessions_and_hides_who_is_watching_by_default()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-np", GroupLevels.User);

        var (status, body) = await GetAsync(user, "/homepage/data/plex", "same-origin");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.True(data.GetProperty("streams").GetBoolean());
        Assert.False(data.GetProperty("showNames").GetBoolean());
        var item = Assert.Single(data.GetProperty("items").EnumerateArray());
        Assert.Equal("tv", item.GetProperty("type").GetString());
        Assert.Equal("Example Show - Pilot", item.GetProperty("nowPlayingTitle").GetString());
        Assert.Equal("S1 · E2", item.GetProperty("nowPlayingBottom").GetString());
        Assert.Equal("pause", item.GetProperty("state").GetString());
        Assert.Equal(50, item.GetProperty("watched").GetInt32());
        Assert.Equal(75, item.GetProperty("transcoded").GetInt32());
        Assert.Equal("Transcoding", item.GetProperty("sessionType").GetString());
        Assert.Equal("Transcode", item.GetProperty("userStream").GetProperty("videoDecision").GetString());
        Assert.Equal("Direct Stream", item.GetProperty("userStream").GetProperty("audioDecision").GetString());
        Assert.Equal(string.Empty, item.GetProperty("user").GetString());
        Assert.Equal(string.Empty, item.GetProperty("userThumb").GetString());
        Assert.Equal(PlexItems.HiddenAddress, item.GetProperty("userAddress").GetString());
        Assert.Equal($"https://app.plex.tv/desktop/#!/server/{FakePlex.MachineId}/details?key=/library/metadata/201", item.GetProperty("address").GetString());
        Assert.Equal("api/v2/homepage/image?source=plex&img=%2Flibrary%2Fmetadata%2F200%2Fart%2F7&height=1350&width=2400&key=201-np",
            item.GetProperty("nowPlayingImageURL").GetString());
        Assert.DoesNotContain("viewer", body, StringComparison.Ordinal);
        Assert.DoesNotContain("10.1.2.3", body, StringComparison.Ordinal);
        Assert.DoesNotContain(FakePlex.Token, body, StringComparison.Ordinal);
        Assert.All(_app.Fake.Requests, request =>
        {
            Assert.Equal(FakePlex.Token, request.Token);
            Assert.DoesNotContain(FakePlex.Token, request.PathAndQuery, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task With_now_playing_off_or_hidden_the_card_is_an_empty_frame_and_plex_isnt_asked()
    {
        await _app.SetUpAsync(settings => settings.StreamsGroupId = GroupLevels.PowerUser);
        using var user = await _app.ClientAsync("plex-frame-user", GroupLevels.User);

        var hidden = await GetAsync(user, "/homepage/data/plex", "same-origin");
        await _app.SetUpAsync(settings => settings.Streams = false);
        var off = await GetAsync(user, "/homepage/data/plex", "same-origin");

        // homepage.js counts an empty answer from a card with regions as a frame, never as data (a success).
        Assert.Equal((HttpStatusCode.OK, "{}"), hidden);
        Assert.Equal((HttpStatusCode.OK, "{}"), off);
        Assert.Empty(_app.Fake.Requests);
    }

    [Fact]
    public async Task Names_and_addresses_follow_the_show_names_settings_and_their_groups()
    {
        await _app.SetUpAsync(settings =>
        {
            settings.ShowStreamNames = true;
            settings.ShowStreamNamesGroupId = GroupLevels.CoAdmin;
            settings.ShowStreamNamesWithoutIp = true;
            settings.ShowStreamNamesWithoutIpGroupId = GroupLevels.PowerUser;
        });
        using var coAdmin = await _app.ClientAsync("plex-names-co", GroupLevels.CoAdmin);
        using var power = await _app.ClientAsync("plex-names-power", GroupLevels.PowerUser);
        using var user = await _app.ClientAsync("plex-names-user", GroupLevels.User);

        var full = (await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/plex/streams")).Data;
        var namesOnly = (await CompatCalls.GetAsync(power, "/api/v2/homepage/plex/streams")).Data;
        var none = (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).Data;

        Assert.Equal(("alice-viewer", "10.1.2.3"), Viewer(full));
        Assert.True(full.GetProperty("showNames").GetBoolean());
        Assert.Equal("1", full.GetProperty("group").GetString());
        Assert.Equal(("alice-viewer", PlexItems.HiddenAddress), Viewer(namesOnly));
        Assert.Equal((string.Empty, PlexItems.HiddenAddress), Viewer(none));
        Assert.False(none.GetProperty("showNames").GetBoolean());

        static (string?, string?) Viewer(JsonElement data)
        {
            var item = Assert.Single(data.GetProperty("content").EnumerateArray());
            return (item.GetProperty("user").GetString(), item.GetProperty("userAddress").GetString());
        }
    }

    [Fact]
    public async Task Compat_streams_answer_with_the_organizr_envelope_and_machine_id()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-compat", GroupLevels.User);

        var result = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams");

        result.AssertSuccess(null);
        Assert.Equal(FakePlex.MachineId, result.Data.GetProperty("plexID").GetString());
        Assert.Equal("4", result.Data.GetProperty("group").GetString());
        Assert.Equal("201", Assert.Single(result.Data.GetProperty("content").EnumerateArray()).GetProperty("ratingKey").GetString());
    }

    [Fact]
    public async Task The_gate_checks_the_item_the_block_and_the_setup_in_order()
    {
        using var guest = _app.Factory.AnonymousClient();
        using var user = await _app.ClientAsync("plex-gate-user", GroupLevels.User);

        await _app.SetUpAsync(enabled: false);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertError(HttpStatusCode.Conflict, "homepagePlexEnabled module is not enabled");

        await _app.SetUpAsync(settings => settings.Streams = false);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertError(HttpStatusCode.Conflict, "homepagePlexStreams module is not enabled");

        await _app.SetUpAsync(settings => settings.RecentGroupId = GroupLevels.PowerUser);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/recent")).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, PlexEndpoints.RecentPath)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(guest, PlexEndpoints.RecentPath)).Status);

        await _app.SetUpAsync(token: false);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/playlists")).AssertError(HttpStatusCode.UnprocessableEntity, "plexToken was not supplied");
        await _app.SetUpAsync(machineId: false);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/playlists")).AssertError(HttpStatusCode.UnprocessableEntity, "plexID was not supplied");
        await _app.SetUpAsync(settings => settings.Url = string.Empty);
        var (status, body) = await GetAsync(user, PlexEndpoints.PlaylistsPath);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("plexURL was not supplied", body, StringComparison.Ordinal);

        Assert.Empty(_app.Fake.Requests);
    }

    [Fact]
    public async Task Plex_failures_become_502_on_the_card_and_organizr_statuses_on_compat_routes()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-down", GroupLevels.User);

        _app.Fake.FailWith = HttpStatusCode.Unauthorized;
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, "/homepage/data/plex")).Status);
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, PlexEndpoints.RecentPath)).Status);
        var refused = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams");
        refused.AssertError(HttpStatusCode.Unauthorized, "Plex API error");
        Assert.Equal(0, refused.Data.GetArrayLength());
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/playlists")).AssertError(HttpStatusCode.InternalServerError, "Plex API error");

        _app.Fake.FailWith = null;
        _app.Fake.Unreachable = true;
        var down = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/recent");
        down.AssertError(HttpStatusCode.UnprocessableEntity, "Plex connection error");
        Assert.DoesNotContain("plex.test", down.Data.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(_app.Factory.Logs.Entries, entry => entry.Message.Contains(FakePlex.Token, StringComparison.Ordinal) || entry.Message.Contains("Connection refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Compat_reads_plex_refuses_or_cant_answer_count_as_failed_loads_but_gate_refusals_dont()
    {
        await _app.SetUpAsync(token: false);
        using var user = await _app.ClientAsync("plex-health", GroupLevels.User);
        var health = _app.Factory.Services.GetRequiredService<WidgetHealth>();

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertError(HttpStatusCode.UnprocessableEntity, "plexToken was not supplied");
        Assert.False(health.Snapshot().ContainsKey(PlexWidget.Type));

        await _app.SetUpAsync();
        _app.Fake.FailWith = HttpStatusCode.Unauthorized;
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertError(HttpStatusCode.Unauthorized, "Plex API error");
        Assert.Equal((true, 1), Loads());

        _app.Fake.FailWith = null;
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertSuccess(null);
        Assert.Equal((false, 1), Loads());

        _app.Fake.Unreachable = true;
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/recent")).AssertError(HttpStatusCode.UnprocessableEntity, "Plex connection error");
        Assert.Equal((true, 2), Loads());

        (bool Failing, int Failures) Loads()
        {
            var loads = health.Snapshot()[PlexWidget.Type];
            return (loads.Failing, loads.Failures);
        }
    }

    [Fact]
    public async Task An_answer_that_breaks_while_being_read_is_treated_like_an_unreachable_server()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-junk", GroupLevels.User);
        _app.Fake.Junk = true;

        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, "/homepage/data/plex")).Status);
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, PlexEndpoints.PlaylistsPath)).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertError(HttpStatusCode.UnprocessableEntity, "Plex connection error");
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/playlists")).AssertError(HttpStatusCode.InternalServerError, "Plex API error");
        (await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "42" })).AssertError(HttpStatusCode.UnprocessableEntity, "Plex connection error");
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/library/metadata/200/art/7"));
    }

    [Fact]
    public async Task Recently_added_merges_the_three_types_newest_first_without_excluded_libraries()
    {
        await _app.SetUpAsync(settings => settings.RecentLimit = 7);
        using var user = await _app.ClientAsync("plex-recent", GroupLevels.User);

        var compat = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/recent");
        var (status, body) = await GetAsync(user, PlexEndpoints.RecentPath);

        compat.AssertSuccess(null);
        var items = compat.Data.GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(["502", "601", "701", "501"], items.Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.Equal(["movie", "tv", "music", "movie"], items.Select(item => item.GetProperty("type").GetString()));
        Assert.Equal(("Example Show", "Season 3"), (items[1].GetProperty("title").GetString(), items[1].GetProperty("secondaryTitle").GetString()));
        // Added a minute ago: Plex may not have its artwork yet, so it gets the placeholder.
        Assert.Contains("img=&", items[0].GetProperty("imageURL").GetString(), StringComparison.Ordinal);
        Assert.Contains("img=%2Flibrary%2Fmetadata%2F501%2Fthumb%2F1&height=600&width=400&key=501-list", items[3].GetProperty("imageURL").GetString(), StringComparison.Ordinal);
        Assert.Equal(["1", "2", "8"], _app.Fake.Requests.Where(r => r.PathAndQuery.StartsWith("/hubs/home/recentlyAdded", StringComparison.Ordinal))
            .Select(r => System.Web.HttpUtility.ParseQueryString(new Uri("http://x" + r.PathAndQuery).Query)["type"]).Order().Distinct());
        Assert.All(_app.Fake.Requests, r => Assert.Contains("X-Plex-Container-Size=7", r.PathAndQuery, StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.OK, status);
        var card = JsonElement.Parse(body);
        Assert.Equal(["502", "501"], card.GetProperty("movies").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.Single(card.GetProperty("tv").EnumerateArray());
        Assert.Single(card.GetProperty("music").EnumerateArray());
        Assert.False(card.GetProperty("empty").GetBoolean());
    }

    [Fact]
    public async Task Playlists_are_video_only_without_private_ones_keyed_by_their_title()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-playlists", GroupLevels.User);

        var result = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/playlists");
        var (_, body) = await GetAsync(user, PlexEndpoints.PlaylistsPath);

        result.AssertSuccess(null);
        var content = result.Data.GetProperty("content");
        var playlist = Assert.Single(content.EnumerateObject());
        Assert.Equal("RoadTrip", playlist.Name);
        Assert.Equal("Road Trip!", playlist.Value.GetProperty("title").GetString());
        Assert.Equal("Desert Drive", playlist.Value.GetProperty("0").GetProperty("title").GetString());
        Assert.Equal("Coast Road", playlist.Value.GetProperty("1").GetProperty("title").GetString());
        Assert.Equal(0, _app.Fake.CountPath("/playlists/11/items"));
        Assert.Equal(0, _app.Fake.CountPath("/playlists/12/items"));

        var card = Assert.Single(JsonElement.Parse(body).GetProperty("playlists").EnumerateArray());
        Assert.Equal(2, card.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Metadata_needs_a_rating_key_and_returns_a_list_of_one()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-meta", GroupLevels.User);

        var found = await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "42" });
        var unknown = await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "43" });

        found.AssertSuccess(null);
        var metadata = Assert.Single(found.Data.GetProperty("content").EnumerateArray()).GetProperty("metadata");
        Assert.Equal("plex://movie/abc", metadata.GetProperty("guid").GetString());
        Assert.Equal(["Drama"], metadata.GetProperty("genres").EnumerateArray().Select(genre => genre.GetString()));
        Assert.Equal("Ann Example", Assert.Single(metadata.GetProperty("actors").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(0, unknown.Data.GetProperty("content").GetArrayLength());
        (await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "Plex Metadata key is not defined");
        (await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "../status/sessions" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Plex Metadata key is invalid");
        Assert.Equal(2, _app.Fake.Requests.Count);
    }

    [Fact]
    public async Task Metadata_is_only_for_callers_allowed_a_block_and_hides_excluded_libraries()
    {
        // The user may only see recently added.
        await _app.SetUpAsync(settings =>
        {
            settings.StreamsGroupId = GroupLevels.CoAdmin;
            settings.Playlist = false;
        });
        using var user = await _app.ClientAsync("plex-meta-one-block", GroupLevels.User);

        var allowed = await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "42" });
        var streamsExcluded = await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "44" });
        var recentExcluded = await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "45" });

        Assert.Equal("42", Assert.Single(allowed.Data.GetProperty("content").EnumerateArray()).GetProperty("ratingKey").GetString());
        streamsExcluded.AssertSuccess(null);
        Assert.Equal(0, streamsExcluded.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(0, recentExcluded.Data.GetProperty("content").GetArrayLength());
        Assert.DoesNotContain("Excluded", streamsExcluded.Data.GetRawText() + recentExcluded.Data.GetRawText(), StringComparison.Ordinal);

        // Past the item gate, but no block for this group: refused before Plex is asked.
        await _app.SetUpAsync(settings =>
        {
            settings.StreamsGroupId = GroupLevels.CoAdmin;
            settings.RecentGroupId = GroupLevels.CoAdmin;
            settings.Playlist = false;
        });
        var requests = _app.Fake.Requests.Count;
        (await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "42" })).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        Assert.Equal(requests, _app.Fake.Requests.Count);
    }

    [Fact]
    public async Task Search_asks_plex_for_the_query_and_leaves_out_excluded_libraries()
    {
        await _app.SetUpAsync(settings => settings.SearchExclude = "5");
        await UseMediaSearchAsync(true, "4");
        using var user = await _app.ClientAsync("plex-search", GroupLevels.User);

        var found = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/%20Road%20%26%20more");
        var road = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/road");

        found.AssertSuccess(null);
        Assert.Equal(0, found.Data.GetProperty("content").GetArrayLength());
        // Section 9 is left out of now playing, 5 out of search: neither shows.
        Assert.Equal(["801", "802"], road.Data.GetProperty("content").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.Equal("Synthetic Road", road.Data.GetProperty("content")[0].GetProperty("title").GetString());
        Assert.Equal(FakePlex.MachineId, road.Data.GetProperty("plexID").GetString());
        var searches = _app.Fake.Requests.Where(request => request.PathAndQuery.StartsWith("/search?", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, searches.Count);
        // Trimmed and escaped into Plex's query string, never into its path; the token stays in its header.
        Assert.StartsWith("/search?query=Road%20%26%20more&", searches[0].PathAndQuery, StringComparison.Ordinal);
        Assert.All(searches, request => Assert.Equal(FakePlex.Token, request.Token));

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/%20")).AssertError(HttpStatusCode.UnprocessableEntity, "Plex search query is not defined");
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/" + new string('a', PlexEndpoints.MaxQueryLength + 1)))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Plex search query is invalid");
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/a%0Ab")).AssertError(HttpStatusCode.UnprocessableEntity, "Plex search query is invalid");
        Assert.Equal(2, _app.Fake.CountPath("/search"));
    }

    [Theory]
    [InlineData(".%20", ".")]
    [InlineData("..%20", "..")]
    public async Task Dot_queries_padded_by_the_card_reach_the_search_route(string segment, string query)
    {
        await _app.SetUpAsync();
        await UseMediaSearchAsync(true, "4");
        using var user = await _app.ClientAsync("plex-dot", GroupLevels.User);

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/" + segment)).AssertSuccess(null);

        Assert.StartsWith("/search?query=" + Uri.EscapeDataString(query) + "&",
            _app.Fake.Requests.Single(request => request.PathAndQuery.StartsWith("/search?", StringComparison.Ordinal)).PathAndQuery, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/v2/homepage/plex/search/AC%2FDC", "AC%2FDC", "AC/DC")]
    [InlineData("/api/v2/homepage/plex/search/AC%2fDC?x=1", "AC%2fDC", "AC/DC")]
    // A typed "%2F" arrives as %252F: decoded once it's "%2F" again, never a slash.
    [InlineData("/api/v2/homepage/plex/search/50%252F50", "50%2F50", "50%2F50")]
    [InlineData("/api/v2/homepage/plex/search/road%20%26%20more/", "road & more", "road & more")]
    // A raw path the server tidied up (dot segments): the route value as it is.
    [InlineData("/api/v2/homepage/plex/search/x/../AC%2FDC/.", "AC%2FDC", "AC%2FDC")]
    // No raw target (some test hosts): the route value as it is.
    [InlineData("", "AC%2FDC", "AC%2FDC")]
    public void Search_decodes_an_encoded_slash_in_the_query_exactly_once(string rawTarget, string routeValue, string query)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget = rawTarget;

        Assert.Equal(query, PlexEndpoints.QueryAsTyped(http, routeValue));
    }

    [Fact]
    public async Task Search_needs_the_item_and_a_block_and_refuses_other_sites_before_plex_is_asked()
    {
        await _app.SetUpAsync(settings =>
        {
            settings.StreamsGroupId = GroupLevels.CoAdmin;
            settings.RecentGroupId = GroupLevels.CoAdmin;
            settings.Playlist = false;
        });
        await UseMediaSearchAsync(true, "4");
        using var user = await _app.ClientAsync("plex-search-no-block", GroupLevels.User);
        using var guest = _app.Factory.AnonymousClient();

        var noBlock = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/road");
        var asGuest = await CompatCalls.GetAsync(guest, "/api/v2/homepage/plex/search/road");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/homepage/plex/search/road", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var crossSite = await CompatCalls.SendAsync(user, request);

        noBlock.AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        Assert.Equal(HttpStatusCode.Unauthorized, asGuest.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, crossSite.Status);
        Assert.Empty(_app.Fake.Requests);
    }

    [Fact]
    public async Task Search_follows_organizrs_media_search_switch_and_group()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-media-search-user", GroupLevels.User);
        using var coAdmin = await _app.ClientAsync("plex-media-search-co", GroupLevels.CoAdmin);

        // Never set: Organizr's default is off.
        var never = await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/plex/search/road");
        await UseMediaSearchAsync(false, "4");
        var off = await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/plex/search/road");
        // On for Co-Admins and up: a Plex viewer below that is refused, as the search box is hidden from them.
        await UseMediaSearchAsync(true, "1");
        var tooLow = await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/search/road");
        Assert.Empty(_app.Fake.Requests);
        var allowed = await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/plex/search/road");
        // A group that isn't a number lets nobody in.
        await UseMediaSearchAsync(true, "co-admins");
        var unreadable = await CompatCalls.GetAsync(coAdmin, "/api/v2/homepage/plex/search/road");

        never.AssertError(HttpStatusCode.Conflict, "mediaSearch module is not enabled");
        off.AssertError(HttpStatusCode.Conflict, "mediaSearch module is not enabled");
        tooLow.AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        allowed.AssertSuccess(null);
        Assert.Equal(["801", "802", "804"], allowed.Data.GetProperty("content").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        unreadable.AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        Assert.Equal(1, _app.Fake.CountPath("/search"));
    }

    /// <summary>Organizr's <c>mediaSearch</c> and <c>mediaSearchAuth</c> as the import keeps them, in the unmapped bag.</summary>
    private Task UseMediaSearchAsync(bool enabled, string groupId) => _app.Factory.UpdateAsync(async db =>
    {
        var json = new System.Text.Json.Nodes.JsonObject { [PlexEndpoints.MediaSearchKey] = enabled, [PlexEndpoints.MediaSearchAuthKey] = groupId }.ToJsonString();
        if (await db.Settings.FindAsync([HomePort.Import.SettingsMap.UnmappedSection], Cancel) is { } row)
        {
            row.Json = json;
        }
        else
        {
            db.Settings.Add(new SettingsSection { Name = HomePort.Import.SettingsMap.UnmappedSection, Json = json, Updated = DateTime.UtcNow });
        }

        await db.SaveChangesAsync(Cancel);
    });

    [Fact]
    public async Task A_plex_that_sends_headers_and_then_stalls_fails_within_the_timeout()
    {
        _app.RequestTimeout = TimeSpan.FromSeconds(2);
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-stall", GroupLevels.User);
        _app.Fake.Stall = true;

        // A stalled body read only ends when it's cancelled, and the test never cancels one: HomePort's own request
        // timeout (2 s here) has to, and the answers then come from HomePort. The deadline is only there so a
        // read nobody cancels fails the test instead of hanging it; it's far above the timeout, so load can't trip it.
        var calls = Task.Run(async () =>
        {
            Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, "/homepage/data/plex")).Status);
            Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, PlexEndpoints.RecentPath)).Status);
            (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertError(HttpStatusCode.UnprocessableEntity, "Plex connection error");
        }, Cancel);
        await calls.WaitAsync(TimeSpan.FromSeconds(90), Cancel);

        Assert.True(_app.Fake.StalledReads >= 3, $"{_app.Fake.StalledReads} stalled reads");
        Assert.Equal(_app.Fake.StalledReads, _app.Fake.StalledReadsCancelled);
    }

    [Fact]
    public async Task Requests_from_another_site_never_reach_plex()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-csrf", GroupLevels.User);

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, PlexEndpoints.RecentPath, "cross-site")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(user, PlexEndpoints.RecentPath, homepageHeader: false)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(user, PlexEndpoints.PlaylistsPath, homepageHeader: false)).Status);
        var (cardStatus, card) = await GetAsync(user, "/homepage/data/plex", "same-site");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/homepage/plex/streams", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var compat = await CompatCalls.SendAsync(user, request);
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/homepage/plex/metadata", UriKind.Relative))
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { key = "42" }),
        };
        post.Headers.Add("Origin", "https://elsewhere.example");
        var metadata = await CompatCalls.SendAsync(user, post);

        Assert.Equal(HttpStatusCode.OK, cardStatus);
        Assert.Equal("{}", card);
        Assert.Equal(HttpStatusCode.Unauthorized, compat.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, metadata.Status);
        Assert.Empty(_app.Fake.Requests);
    }

    [Fact]
    public async Task Artwork_comes_only_from_plex_paths_on_the_configured_server()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-art", GroupLevels.User);

        var art = await ImageAsync(user, "/library/metadata/200/art/7");
        var outside = await ImageAsync(user, "https://elsewhere.example/a.jpg");
        var traversal = await ImageAsync(user, "/library/metadata/1/thumb/../../../status/sessions");
        var query = await ImageAsync(user, "/library/metadata/1/thumb/2?X-Plex-Token=x");

        Assert.Equal(FakePlex.Jpeg, art);
        Assert.NotEqual(FakePlex.Jpeg, outside);
        Assert.NotEqual(FakePlex.Jpeg, traversal);
        Assert.NotEqual(FakePlex.Jpeg, query);
        var photo = Assert.Single(_app.Fake.Requests, request => request.PathAndQuery.StartsWith("/photo/", StringComparison.Ordinal));
        Assert.StartsWith("/photo/:/transcode?width=600&height=300&minSize=1&upscale=1&url=%2Flibrary%2Fmetadata%2F200%2Fart%2F7", photo.PathAndQuery, StringComparison.Ordinal);
        Assert.Equal(FakePlex.Token, photo.Token);
    }

    [Fact]
    public async Task Artwork_of_excluded_libraries_and_hidden_playlists_is_refused()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-art-hidden", GroupLevels.User);

        Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, "/library/metadata/42/thumb/9"));
        // The same item at another size: the library lookup is cached.
        Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, "/library/metadata/42/thumb/9", width: 1200));
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/library/metadata/44/thumb/1"));
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/library/metadata/45/art/1"));
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/library/metadata/999/thumb/1"));
        Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, "/playlists/10/composite/1"));
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/playlists/11/composite/1"));
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/playlists/12/composite/1"));

        Assert.Equal(1, _app.Fake.CountPath("/library/metadata/42"));
        Assert.Equal(3, _app.Fake.CountPath("/photo/:/transcode"));
    }

    [Fact]
    public async Task A_cached_copy_of_artwork_from_a_library_excluded_later_is_never_served()
    {
        // Cached while nothing was excluded.
        await _app.SetUpAsync(settings =>
        {
            settings.StreamsExclude = string.Empty;
            settings.RecentExclude = string.Empty;
        });
        using var user = await _app.ClientAsync("plex-art-cached", GroupLevels.User);
        const string fresh = "/library/metadata/44/thumb/1", aged = "/library/metadata/44/art/1", agedDown = "/library/metadata/44/banner/1";
        foreach (var img in new[] { fresh, aged, agedDown })
        {
            Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, img));
            Assert.True(File.Exists(CacheFile(img)));
        }

        File.SetLastWriteTimeUtc(CacheFile(aged), DateTime.UtcNow - HomepageImages.CacheLifetime - TimeSpan.FromHours(1));
        File.SetLastWriteTimeUtc(CacheFile(agedDown), DateTime.UtcNow - HomepageImages.CacheLifetime - TimeSpan.FromHours(1));

        // Now item 44's library (9) is excluded.
        await _app.SetUpAsync();

        // Plex down: access can't be checked, so the expired copy isn't the fallback (but it isn't deleted either).
        _app.Fake.Unreachable = true;
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, agedDown));
        Assert.True(File.Exists(CacheFile(agedDown)));

        _app.Fake.Unreachable = false;
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, fresh));
        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, aged));
        Assert.False(File.Exists(CacheFile(fresh)));
        Assert.False(File.Exists(CacheFile(aged)));
        Assert.Equal(3, _app.Fake.CountPath("/photo/:/transcode"));
    }

    [Fact]
    public async Task An_expired_copy_of_allowed_artwork_still_covers_for_plex_being_down()
    {
        await _app.SetUpAsync(settings =>
        {
            settings.StreamsExclude = string.Empty;
            settings.RecentExclude = string.Empty;
        });
        using var user = await _app.ClientAsync("plex-art-stale", GroupLevels.User);
        const string img = "/library/metadata/42/thumb/9";
        Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, img));
        File.SetLastWriteTimeUtc(CacheFile(img), DateTime.UtcNow - HomepageImages.CacheLifetime - TimeSpan.FromHours(1));
        _app.Fake.Unreachable = true;

        Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, img));
    }

    private string CacheFile(string img) =>
        HomepageImages.CachePath(_app.Factory.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>(), "plex", new HomepageImageRequest(img, 300, 600, null),
            $"http://plex.test:32400/\n{FakePlex.MachineId}");

    [Fact]
    public async Task Artwork_cached_from_another_server_is_never_served()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-art-server", GroupLevels.User);
        const string img = "/library/metadata/42/thumb/9";

        await ImageAsync(user, img);
        await ImageAsync(user, img);
        Assert.Equal(1, _app.Fake.CountPath("/photo/:/transcode"));
        Assert.True(File.Exists(CacheFile(img)));

        await _app.SetUpAsync(settings => settings.Url = "http://other-plex.test:32400");
        Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, img));
        Assert.Equal(2, _app.Fake.CountPath("/photo/:/transcode"));

        await using (var scope = _app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PlexSettings.MachineIdSecret, "another-machine", Cancel);
        }

        Assert.Equal(FakePlex.Jpeg, await ImageAsync(user, img));
        Assert.Equal(3, _app.Fake.CountPath("/photo/:/transcode"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"MediaContainer\": []}")]
    [InlineData("[]")]
    public async Task An_answer_without_a_media_container_is_unreadable_not_empty(string body)
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-no-container", GroupLevels.User);
        _app.Fake.RawBody = body;

        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, "/homepage/data/plex")).Status);
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, PlexEndpoints.RecentPath)).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/plex/streams")).AssertError(HttpStatusCode.UnprocessableEntity, "Plex connection error");
        (await CompatCalls.PostAsync(user, "/api/v2/homepage/plex/metadata", new { key = "42" })).AssertError(HttpStatusCode.UnprocessableEntity, "Plex connection error");
    }

    [Fact]
    public async Task Playlist_artwork_needs_the_playlists_block()
    {
        await _app.SetUpAsync(settings => settings.PlaylistGroupId = GroupLevels.CoAdmin);
        using var user = await _app.ClientAsync("plex-art-no-playlists", GroupLevels.User);

        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/playlists/10/composite/1"));
        Assert.Empty(_app.Fake.Requests);
    }

    [Fact]
    public async Task Artwork_is_only_for_callers_who_may_see_a_block()
    {
        await _app.SetUpAsync(settings =>
        {
            settings.StreamsGroupId = GroupLevels.CoAdmin;
            settings.RecentGroupId = GroupLevels.CoAdmin;
            settings.Playlist = false;
        });
        using var user = await _app.ClientAsync("plex-art-denied", GroupLevels.User);

        Assert.NotEqual(FakePlex.Jpeg, await ImageAsync(user, "/library/metadata/200/thumb/7"));
        Assert.Empty(_app.Fake.Requests);
    }

    [Fact]
    public async Task The_card_renders_only_the_blocks_the_caller_may_see_each_with_its_own_refresh()
    {
        await _app.SetUpAsync(settings =>
        {
            settings.RecentRefreshMs = 120_000;
            settings.StreamRefreshMs = 30_000;
            settings.PlaylistGroupId = GroupLevels.CoAdmin;
        });
        using var user = await _app.ClientAsync("plex-card", GroupLevels.User);
        using var coAdmin = await _app.ClientAsync("plex-card-co", GroupLevels.CoAdmin);

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var adminPage = await coAdmin.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("data-hp-src=\"/homepage/data/plex\" data-hp-interval=\"30000\"", page, StringComparison.Ordinal);
        Assert.Contains($"data-hp-src=\"{PlexEndpoints.RecentPath}\" data-hp-interval=\"120000\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-list=\"items\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain(PlexEndpoints.PlaylistsPath, page, StringComparison.Ordinal);
        Assert.Contains($"data-hp-src=\"{PlexEndpoints.PlaylistsPath}\" data-hp-interval=\"0\"", adminPage, StringComparison.Ordinal);
        Assert.Contains("css/widgets/plex", page, StringComparison.Ordinal);
        Assert.Empty(_app.Fake.Requests);
    }

    [Fact]
    public async Task The_card_has_a_search_box_only_for_those_the_search_route_lets_in()
    {
        await _app.SetUpAsync();
        using var user = await _app.ClientAsync("plex-card-search", GroupLevels.User);
        using var coAdmin = await _app.ClientAsync("plex-card-search-co", GroupLevels.CoAdmin);

        var off = await coAdmin.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        await UseMediaSearchAsync(true, "1");
        var coAdminPage = await coAdmin.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var userPage = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.DoesNotContain("data-hp-plex-search", off, StringComparison.Ordinal);
        Assert.Contains("<form class=\"hp-plex-search\" role=\"search\" data-hp-plex-search", coAdminPage, StringComparison.Ordinal);
        // Each card's box has its own id (every homepage tab is drawn into the page), and its label points at it.
        var box = System.Text.RegularExpressions.Regex.Match(coAdminPage, "<label class=\"hp-visually-hidden\" for=\"(hp-plex-search-[0-9a-f]{8})\">Search Plex</label>\\s*<input id=\"([^\"]+)\" type=\"search\"");
        Assert.True(box.Success);
        Assert.Equal(box.Groups[1].Value, box.Groups[2].Value);
        Assert.Contains("js/widgets/plex", coAdminPage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-plex-search", userPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Artwork_decisions_are_kept_per_server_so_a_replaced_server_is_asked_again()
    {
        using var access = new PlexImageAccess();
        using var http = new HttpClient(_app.Fake, disposeHandler: false) { BaseAddress = new Uri("http://plex.test:32400/") };
        var client = new PlexClient(http);
        PlexSource Source(string url, string machineId) =>
            new(new PlexSettings { Url = url, Playlist = true, PlaylistGroupId = GroupLevels.User, StreamsExclude = "9" }, client, FakePlex.Token, machineId);
        Task<bool> AllowsAsync(PlexSource source, string path) => access.AllowsAsync(source, path, GroupLevels.User, Cancel);

        // The first server: item 44 is in the excluded library and playlist 20 doesn't exist.
        Assert.False(await AllowsAsync(Source("http://plex.test:32400", "server-a"), "/library/metadata/44/thumb/1"));
        Assert.False(await AllowsAsync(Source("http://plex.test:32400", "server-a"), "/playlists/20/composite/1"));
        // The same server written another way is the same cache entry.
        Assert.False(await AllowsAsync(Source(" http://plex.test:32400/ ", "server-a"), "/library/metadata/44/thumb/1"));
        Assert.Equal(1, _app.Fake.CountPath("/library/metadata/44"));

        // Another server at the same URL, where item 44 is in a library that's shown and playlist 20 is visible.
        _app.Fake.RawBody = """{"MediaContainer":{"Metadata":[{"ratingKey":"44","type":"movie","title":"Shown","librarySectionID":1},{"ratingKey":"20","key":"/playlists/20/items","title":"Shared","playlistType":"video"}]}}""";
        Assert.True(await AllowsAsync(Source("http://plex.test:32400", "server-b"), "/library/metadata/44/thumb/1"));
        Assert.True(await AllowsAsync(Source("http://plex.test:32400", "server-b"), "/playlists/20/composite/1"));
        Assert.Equal(2, _app.Fake.CountPath("/library/metadata/44"));
    }

    private static async Task<byte[]> ImageAsync(HttpClient client, string img, int width = 600)
    {
        // As the homepage's own <img> asks: only first-party requests may make HomePort call Plex.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri($"/api/v2/homepage/image?source=plex&img={Uri.EscapeDataString(img)}&height=300&width={width}&key=k", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(Cancel);
    }
}
