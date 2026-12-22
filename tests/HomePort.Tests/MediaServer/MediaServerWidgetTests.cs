using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Emby;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.MediaServer;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.MediaServer;

public sealed class MediaServerWidgetTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static TheoryData<string> Apps => ["jellyfin", "emby"];

    /// <summary>A homepage data route, as homepage.js calls it (with the homepage header unless <paramref name="homepageHeader"/> is false).</summary>
    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path, string? fetchSite = "same-origin", bool homepageHeader = true)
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
        if (homepageHeader && response.StatusCode != HttpStatusCode.NotFound)
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        }

        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private static async Task<byte[]> ImageAsync(HttpClient client, string type, string img, string imageType = "Primary", string fetchSite = "same-origin")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri($"/api/v2/homepage/image?source={type}&img={Uri.EscapeDataString(img)}&height=300&width=200&key=k&type={imageType}", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", fetchSite);
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(Cancel);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Now_playing_shows_what_the_library_account_sees_and_hides_who_is_watching_by_default(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("np", GroupLevels.User);

        var (status, body) = await GetAsync(user, $"/homepage/{type}/streams");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.False(data.GetProperty("showNames").GetBoolean());
        // The idle session has nothing playing, and "kid" can't see the home video.
        var item = Assert.Single(data.GetProperty("items").EnumerateArray());
        Assert.Equal("tv", item.GetProperty("type").GetString());
        Assert.Equal("Example Show - Pilot", item.GetProperty("nowPlayingTitle").GetString());
        Assert.Equal("S1 · E2", item.GetProperty("nowPlayingBottom").GetString());
        Assert.Equal("pause", item.GetProperty("state").GetString());
        Assert.Equal(50, item.GetProperty("watched").GetInt32());
        Assert.Equal(75, item.GetProperty("transcoded").GetInt32());
        Assert.Equal("Transcoding", item.GetProperty("sessionType").GetString());
        var stream = item.GetProperty("userStream");
        Assert.Equal(("Transcode", "Direct Stream", "1080", "hevc", "h264"), (stream.GetProperty("videoDecision").GetString(),
            stream.GetProperty("audioDecision").GetString(), stream.GetProperty("videoResolution").GetString(),
            stream.GetProperty("sourceVideoCodec").GetString(), stream.GetProperty("videoCodec").GetString()));
        Assert.Equal(string.Empty, item.GetProperty("user").GetString());
        Assert.Equal(MediaItems.HiddenAddress, item.GetProperty("userAddress").GetString());
        Assert.Equal($"api/v2/homepage/image?source={type}&img={FakeMediaServer.SeriesId}&height=1350&width=2400&key={FakeMediaServer.SeriesId}-np&type=Backdrop",
            item.GetProperty("nowPlayingImageURL").GetString());
        Assert.Equal(type == "jellyfin"
                ? $"{MediaTestApp.JellyfinPublicUrl}/web/index.html#/details?id={FakeMediaServer.EpisodeId}&serverId={FakeMediaServer.ServerId}"
                : $"https://app.emby.media/#!/item?id={FakeMediaServer.EpisodeId}&serverId={FakeMediaServer.ServerId}",
            item.GetProperty("address").GetString());
        Assert.DoesNotContain("viewer", body, StringComparison.Ordinal);
        Assert.DoesNotContain("10.1.2.3", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Hidden Home Video", body, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeMediaServer.ApiKey, body, StringComparison.Ordinal);
        Assert.All(app.Fake.Requests, request =>
        {
            Assert.Equal(FakeMediaServer.ApiKey, request.Key);
            Assert.DoesNotContain(FakeMediaServer.ApiKey, request.PathAndQuery, StringComparison.Ordinal);
            // Jellyfin is reached at the single sign-on URL's path.
            Assert.StartsWith(type == "jellyfin" ? "/jellyfin/" : "/", request.PathAndQuery, StringComparison.Ordinal);
        });
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Names_and_addresses_follow_the_show_names_settings_shared_with_plex(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync(settings => settings.LibraryUser = string.Empty, shared: plex =>
        {
            plex.ShowStreamNames = true;
            plex.ShowStreamNamesGroupId = GroupLevels.CoAdmin;
            plex.ShowStreamNamesWithoutIp = true;
            plex.ShowStreamNamesWithoutIpGroupId = GroupLevels.PowerUser;
        });
        using var coAdmin = await app.ClientAsync("names-co", GroupLevels.CoAdmin);
        using var power = await app.ClientAsync("names-power", GroupLevels.PowerUser);
        using var user = await app.ClientAsync("names-user", GroupLevels.User);

        var full = (await CompatCalls.GetAsync(coAdmin, $"/api/v2/homepage/{type}/streams")).Data;
        var namesOnly = (await CompatCalls.GetAsync(power, $"/api/v2/homepage/{type}/streams")).Data;
        var none = (await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/streams")).Data;

        // The first administrator sees the home video too.
        Assert.Equal([("alice-viewer", "10.1.2.3"), ("bob-viewer", "10.9.9.9")], Viewers(full));
        Assert.True(full.GetProperty("showNames").GetBoolean());
        Assert.Equal("1", full.GetProperty("group").GetString());
        Assert.Equal([("alice-viewer", MediaItems.HiddenAddress), ("bob-viewer", MediaItems.HiddenAddress)], Viewers(namesOnly));
        Assert.Equal([(string.Empty, MediaItems.HiddenAddress), (string.Empty, MediaItems.HiddenAddress)], Viewers(none));
        Assert.False(none.GetProperty("showNames").GetBoolean());

        static List<(string?, string?)> Viewers(JsonElement data) =>
            [.. data.GetProperty("content").EnumerateArray().Select(item => (item.GetProperty("user").GetString(), item.GetProperty("userAddress").GetString()))];
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task The_gate_checks_the_item_the_block_and_the_setup_in_order(string type)
    {
        using var app = new MediaTestApp(type);
        var title = app.Title;
        using var guest = app.Factory.AnonymousClient();
        using var user = await app.ClientAsync("gate-user", GroupLevels.User);
        var streams = $"/api/v2/homepage/{type}/streams";

        await app.SetUpAsync(enabled: false);
        (await CompatCalls.GetAsync(user, streams)).AssertError(HttpStatusCode.Conflict, $"homepage{title}Enabled module is not enabled");

        await app.SetUpAsync(settings => settings.Streams = false);
        (await CompatCalls.GetAsync(user, streams)).AssertError(HttpStatusCode.Conflict, $"homepage{title}Streams module is not enabled");

        await app.SetUpAsync(settings => settings.RecentGroupId = GroupLevels.PowerUser);
        (await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/recent")).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, $"/homepage/{type}/recent")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(guest, $"/homepage/{type}/recent")).Status);

        await app.SetUpAsync(key: false);
        (await CompatCalls.GetAsync(user, streams)).AssertError(HttpStatusCode.UnprocessableEntity, $"{type}Token was not supplied");
        await app.SetUpAsync(url: false);
        var (status, body) = await GetAsync(user, $"/homepage/{type}/streams");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains($"{type}URL was not supplied", body, StringComparison.Ordinal);

        Assert.Empty(app.Fake.Requests);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Server_failures_become_502_on_the_card_and_organizr_statuses_on_compat_routes(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("down", GroupLevels.User);

        app.Fake.FailWith = HttpStatusCode.Unauthorized;
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, $"/homepage/{type}/streams")).Status);
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, $"/homepage/{type}/recent")).Status);
        var refused = await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/streams");
        refused.AssertError(HttpStatusCode.Unauthorized, $"{app.Title} API error");
        Assert.Equal(0, refused.Data.GetArrayLength());

        app.Fake.FailWith = null;
        app.Fake.Unreachable = true;
        var down = await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/recent");
        down.AssertError(HttpStatusCode.UnprocessableEntity, $"{app.Title} connection error");
        Assert.DoesNotContain(".test", down.Data.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(app.Factory.Logs.Entries, entry =>
            entry.Message.Contains(FakeMediaServer.ApiKey, StringComparison.Ordinal) || entry.Message.Contains("Connection refused", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Compat_reads_the_server_refuses_or_cant_answer_count_as_failed_loads(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("health", GroupLevels.User);
        var health = app.Factory.Services.GetRequiredService<WidgetHealth>();

        app.Fake.FailWith = HttpStatusCode.Unauthorized;
        (await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/streams")).AssertError(HttpStatusCode.Unauthorized, $"{app.Title} API error");
        Assert.Equal((true, 1), Loads());

        app.Fake.FailWith = null;
        app.Fake.Unreachable = true;
        (await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/recent")).AssertError(HttpStatusCode.UnprocessableEntity, $"{app.Title} connection error");
        Assert.Equal((true, 2), Loads());

        (bool Failing, int Failures) Loads()
        {
            var loads = health.Snapshot()[type];
            return (loads.Failing, loads.Failures);
        }
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Answers_that_break_while_read_or_arent_what_was_asked_for_are_unreadable_not_500s(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("junk", GroupLevels.User);

        app.Fake.Junk = true;
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, $"/homepage/{type}/streams")).Status);
        (await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/streams")).AssertError(HttpStatusCode.UnprocessableEntity, $"{app.Title} connection error");
        (await CompatCalls.PostAsync(user, $"/api/v2/homepage/{type}/metadata", new { key = FakeMediaServer.NewMovieId }))
            .AssertError(HttpStatusCode.UnprocessableEntity, $"{app.Title} connection error");
        Assert.NotEqual(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.NewMovieId));

        app.Fake.Junk = false;
        foreach (var raw in new[] { "{}", "\"text\"", "[1, 2]", "{\"a\": 1, \"a\": 2}", "[{\"Id\": 5}]" })
        {
            app.Fake.RawBody = raw;
            Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, $"/homepage/{type}/recent")).Status);
        }
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task A_server_that_sends_headers_and_then_stalls_fails_within_the_timeout(string type)
    {
        using var app = new MediaTestApp(type) { RequestTimeout = TimeSpan.FromSeconds(1) };
        await app.SetUpAsync();
        using var user = await app.ClientAsync("stall", GroupLevels.User);
        app.Fake.Stall = true;

        // The bodies never end, so answering at all means HomePort gave up reading them.
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, $"/homepage/{type}/streams")).Status);
        (await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/recent")).AssertError(HttpStatusCode.UnprocessableEntity, $"{app.Title} connection error");

        Assert.True(app.Fake.StalledReadsCancelled > 0);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Recently_added_is_the_library_account_s_newest_items_of_three_types(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync(shared: plex => plex.RecentLimit = 7);
        using var user = await app.ClientAsync("recent", GroupLevels.User);

        var compat = await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/recent");
        var (status, body) = await GetAsync(user, $"/homepage/{type}/recent");

        compat.AssertSuccess(null);
        var items = compat.Data.GetProperty("content").EnumerateArray().ToList();
        Assert.Equal([FakeMediaServer.NewMovieId, FakeMediaServer.EpisodeId, FakeMediaServer.AlbumId, FakeMediaServer.OlderMovieId],
            items.Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.Equal(["movie", "tv", "music", "movie"], items.Select(item => item.GetProperty("type").GetString()));
        Assert.Equal(("Test Band", "Synthetic Album"), (items[2].GetProperty("title").GetString(), items[2].GetProperty("secondaryTitle").GetString()));
        // An episode shows its series' poster.
        Assert.Equal($"api/v2/homepage/image?source={type}&img={FakeMediaServer.SeriesId}&height=600&width=400&key={FakeMediaServer.SeriesId}-list&type=Primary",
            items[1].GetProperty("imageURL").GetString());
        var latest = app.Fake.Requests.Where(request => request.PathAndQuery.Contains("Latest", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, latest.Count);
        Assert.All(latest, request =>
        {
            Assert.Contains("Limit=7", request.PathAndQuery, StringComparison.Ordinal);
            Assert.Contains(FakeMediaServer.KidId, request.PathAndQuery, StringComparison.Ordinal);
            // Emby only sends the year when it's asked for.
            Assert.Equal(type == "emby", request.PathAndQuery.Contains("ProductionYear", StringComparison.Ordinal));
        });
        // Emby answers IncludeItemTypes=MusicAlbum with every type, so it's asked for Audio, which it groups into albums.
        Assert.Equal(type == "emby" ? 2 : 0, latest.Count(request => request.PathAndQuery.Contains("IncludeItemTypes=Audio&", StringComparison.Ordinal)));

        Assert.Equal(HttpStatusCode.OK, status);
        var card = JsonElement.Parse(body);
        Assert.Equal([FakeMediaServer.NewMovieId, FakeMediaServer.OlderMovieId], card.GetProperty("movies").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.Single(card.GetProperty("tv").EnumerateArray());
        Assert.Single(card.GetProperty("music").EnumerateArray());
        Assert.False(card.GetProperty("empty").GetBoolean());
        // The account is looked up once and kept.
        Assert.Equal(1, app.Fake.Count("/Users"));
    }

    [Fact]
    public async Task Jellyfin_10_8_and_older_is_asked_on_its_per_user_routes()
    {
        using var app = new MediaTestApp("jellyfin");
        await app.SetUpAsync();
        using var user = await app.ClientAsync("legacy", GroupLevels.User);
        app.Fake.LegacyOnly = true;

        var recent = await CompatCalls.GetAsync(user, "/api/v2/homepage/jellyfin/recent");
        var metadata = await CompatCalls.PostAsync(user, "/api/v2/homepage/jellyfin/metadata", new { key = FakeMediaServer.NewMovieId });
        // The old item route returns any item; the library account's view still decides.
        var hidden = await CompatCalls.PostAsync(user, "/api/v2/homepage/jellyfin/metadata", new { key = FakeMediaServer.HiddenMovieId });

        recent.AssertSuccess(null);
        Assert.Equal(4, recent.Data.GetProperty("content").GetArrayLength());
        Assert.Equal("Brand New Film", Assert.Single(metadata.Data.GetProperty("content").EnumerateArray()).GetProperty("title").GetString());
        hidden.AssertSuccess(null);
        Assert.Equal(0, hidden.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(3, app.Fake.Count($"/Users/{FakeMediaServer.KidId}/Items/Latest"));
        Assert.Equal(0, app.Fake.Count($"/Users/{FakeMediaServer.KidId}/Items/{FakeMediaServer.HiddenMovieId}"));
    }

    [Fact]
    public async Task Jellyfin_ids_in_another_spelling_name_the_same_item()
    {
        using var app = new MediaTestApp("jellyfin");
        await app.SetUpAsync();
        using var user = await app.ClientAsync("spelling", GroupLevels.User);
        static string Dashed(string id) => Guid.Parse(id).ToString("D").ToUpperInvariant();

        var found = await CompatCalls.PostAsync(user, "/api/v2/homepage/jellyfin/metadata", new { key = Dashed(FakeMediaServer.NewMovieId) });
        var hidden = await CompatCalls.PostAsync(user, "/api/v2/homepage/jellyfin/metadata", new { key = Dashed(FakeMediaServer.HiddenMovieId) });

        Assert.Equal(FakeMediaServer.NewMovieId, Assert.Single(found.Data.GetProperty("content").EnumerateArray()).GetProperty("ratingKey").GetString());
        Assert.Equal(0, hidden.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, "jellyfin", Dashed(FakeMediaServer.NewMovieId)));
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, "jellyfin", Dashed(FakeMediaServer.HiddenMovieId)));
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task One_image_request_uses_one_server_for_its_cache_scope_its_check_and_its_fetch(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        var mediaApp = MediaServerApps.Find(type);
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var context = new HomepageWidgetContext(http, new HomepageItem { Type = type, Enabled = true }, $"homepage.{type}", GroupLevels.User);
        var request = new HomepageImageRequest(FakeMediaServer.NewMovieId, 300, 200, "Primary");

        var cacheScope = await MediaImages.CacheScopeAsync(mediaApp, context);
        // An admin points the widget at another server while the image request is under way.
        await app.SetKeyAsync("synthetic-other-server-key");

        Assert.Equal(FakeMediaServer.Jpeg, await MediaImages.LoadAsync(mediaApp, request, context));
        Assert.True(await MediaImages.CanServeCachedAsync(mediaApp, request, context));
        Assert.Equal(cacheScope, await MediaImages.CacheScopeAsync(mediaApp, context));
        Assert.All(app.Fake.Requests, sent => Assert.Equal(FakeMediaServer.ApiKey, sent.Key));

        // The next request sees the new server.
        var next = new HomepageWidgetContext(new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider },
            new HomepageItem { Type = type, Enabled = true }, $"homepage.{type}", GroupLevels.User);
        Assert.NotEqual(cacheScope, await MediaImages.CacheScopeAsync(mediaApp, next));
    }

    [Theory]
    [InlineData("jellyfin", false)]
    [InlineData("jellyfin", true)]
    [InlineData("emby", false)]
    public async Task Items_from_a_library_the_account_cant_open_stay_hidden_though_an_ids_query_would_list_them(string type, bool legacy)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("library", GroupLevels.User);
        app.Fake.LegacyOnly = legacy;

        var streams = await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/streams");
        var metadata = await CompatCalls.PostAsync(user, $"/api/v2/homepage/{type}/metadata", new { key = FakeMediaServer.HiddenMovieId });
        var image = await ImageAsync(user, type, FakeMediaServer.HiddenMovieId);
        var shown = await ImageAsync(user, type, FakeMediaServer.NewMovieId);

        Assert.DoesNotContain("Hidden Home Video", streams.Data.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, metadata.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(HomepageImages.Placeholder, image);
        Assert.Equal(FakeMediaServer.Jpeg, shown);
        // Only queries rooted in a library the account can open list items by id: an unrooted one would skip its library scope.
        Assert.All(app.Fake.Requests.Where(request => request.PathAndQuery.Contains("Ids=", StringComparison.OrdinalIgnoreCase)), request =>
        {
            Assert.Contains("Recursive=true", request.PathAndQuery, StringComparison.Ordinal);
            Assert.DoesNotContain($"ParentId={FakeMediaServer.HomeVideosLibraryId}", request.PathAndQuery, StringComparison.Ordinal);
            Assert.Matches("ParentId=[0-9a-f]{32}&", request.PathAndQuery);
        });
        // Jellyfin is asked on /UserViews first; 10.8 and Emby answer on /Users/<id>/Views.
        Assert.Equal(type == "jellyfin" ? 1 : 0, app.Fake.Count("/UserViews"));
        Assert.Equal(type == "jellyfin" && !legacy ? 0 : 1, app.Fake.Count($"/Users/{FakeMediaServer.KidId}/Views"));
        Assert.Equal(0, app.Fake.Count($"/Items/{FakeMediaServer.HiddenMovieId}/Images/Primary"));
    }

    [Fact]
    public async Task A_jellyfin_10_8_error_for_a_hidden_item_hides_that_item_only_and_isnt_kept()
    {
        using var app = new MediaTestApp("jellyfin");
        await app.SetUpAsync();
        using var user = await app.ClientAsync("ancestor-500", GroupLevels.User);
        // 10.8 answers 500 to the ancestors of an item in a library the user can't open.
        app.Fake.LegacyOnly = true;
        var hiddenAncestors = $"/Items/{FakeMediaServer.HiddenMovieId}/Ancestors";

        var (status, body) = await GetAsync(user, "/homepage/jellyfin/streams");
        var again = await CompatCalls.GetAsync(user, "/api/v2/homepage/jellyfin/streams");
        var metadata = await CompatCalls.PostAsync(user, "/api/v2/homepage/jellyfin/metadata", new { key = FakeMediaServer.HiddenMovieId });
        var image = await ImageAsync(user, "jellyfin", FakeMediaServer.HiddenMovieId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([FakeMediaServer.EpisodeId], JsonElement.Parse(body).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        again.AssertSuccess(null);
        Assert.Equal(FakeMediaServer.EpisodeId, Assert.Single(again.Data.GetProperty("content").EnumerateArray()).GetProperty("ratingKey").GetString());
        metadata.AssertSuccess(null);
        Assert.Equal(0, metadata.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(HomepageImages.Placeholder, image);
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, "jellyfin", FakeMediaServer.SeriesId));
        // Asked each time (the error isn't kept), while the episode's answer is.
        Assert.Equal(4, app.Fake.Count(hiddenAncestors));
        Assert.Equal(1, app.Fake.Count($"/Items/{FakeMediaServer.EpisodeId}/Ancestors"));
    }

    [Theory]
    [InlineData("jellyfin", false)]
    [InlineData("jellyfin", true)]
    [InlineData("emby", false)]
    public async Task Libraries_the_account_sees_only_through_grouped_views_are_shown(string type, bool legacy)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("grouped", GroupLevels.User);
        app.Fake.LegacyOnly = legacy;
        // Kid's films and shows come as made-up grouped views; the items' ancestors still name the libraries.
        app.Fake.Grouped = true;

        var streams = await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/streams");
        var metadata = await CompatCalls.PostAsync(user, $"/api/v2/homepage/{type}/metadata", new { key = FakeMediaServer.NewMovieId });
        var hidden = await CompatCalls.PostAsync(user, $"/api/v2/homepage/{type}/metadata", new { key = FakeMediaServer.HiddenMovieId });

        Assert.Equal([FakeMediaServer.EpisodeId], streams.Data.GetProperty("content").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.Equal("Brand New Film", Assert.Single(metadata.Data.GetProperty("content").EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.SeriesId));
        Assert.Equal(0, hidden.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, FakeMediaServer.HiddenMovieId));
    }

    [Theory]
    [InlineData("jellyfin", false)]
    [InlineData("jellyfin", true)]
    [InlineData("emby", false)]
    public async Task Items_the_account_cant_see_for_their_rating_stay_hidden_though_their_library_is_allowed(string type, bool legacy)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("rated", GroupLevels.User);
        app.Fake.LegacyOnly = legacy;
        app.Fake.PlaysRated = true;

        var (status, body) = await GetAsync(user, $"/homepage/{type}/streams");
        var rated = await CompatCalls.PostAsync(user, $"/api/v2/homepage/{type}/metadata", new { key = FakeMediaServer.RatedMovieId });
        var shown = await CompatCalls.PostAsync(user, $"/api/v2/homepage/{type}/metadata", new { key = FakeMediaServer.NewMovieId });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([FakeMediaServer.EpisodeId], JsonElement.Parse(body).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.DoesNotContain("Rated Film", body, StringComparison.Ordinal);
        Assert.Equal(0, rated.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, FakeMediaServer.RatedMovieId));
        Assert.Single(shown.Data.GetProperty("content").EnumerateArray());
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.NewMovieId));
        Assert.Equal(0, app.Fake.Count($"/Items/{FakeMediaServer.RatedMovieId}/Images/Primary"));
        // One query per library the playing items are in (shows, films; home videos isn't allowed), then answers are kept.
        var rooted = app.Fake.Requests.Select(request => request.PathAndQuery).Where(path => path.Contains("Ids=", StringComparison.Ordinal))
            .Select(path => path[path.IndexOf("ParentId=", StringComparison.Ordinal)..]).Distinct().Count();
        Assert.Equal(legacy || type == "emby" ? 3 : 2, rooted);
    }

    [Theory]
    [InlineData("jellyfin", false, false)]
    [InlineData("jellyfin", true, false)]
    [InlineData("jellyfin", false, true)]
    [InlineData("emby", false, false)]
    [InlineData("emby", true, false)]
    [InlineData("emby", false, true)]
    public async Task Music_albums_show_only_when_the_account_may_see_them_also_on_emby_where_they_have_no_ancestors(string type, bool withoutMusic, bool rated)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("album", GroupLevels.User);
        app.Fake.KidWithoutMusic = withoutMusic;
        app.Fake.AlbumRated = rated;
        var shown = !withoutMusic && !rated;

        var metadata = await CompatCalls.PostAsync(user, $"/api/v2/homepage/{type}/metadata", new { key = FakeMediaServer.AlbumId });
        var image = await ImageAsync(user, type, FakeMediaServer.AlbumId);

        metadata.AssertSuccess(null);
        Assert.Equal(shown ? 1 : 0, metadata.Data.GetProperty("content").GetArrayLength());
        Assert.Equal(shown ? FakeMediaServer.Jpeg : HomepageImages.Placeholder, image);
        Assert.Equal(shown ? 1 : 0, app.Fake.Count($"/Items/{FakeMediaServer.AlbumId}/Images/Primary"));
        // Emby: one query as the account asking for albums by type per library it can open, and the answer is kept.
        var typed = app.Fake.Requests.Where(request => request.PathAndQuery.Contains("IncludeItemTypes=MusicAlbum", StringComparison.Ordinal)).ToList();
        Assert.Equal(type == "jellyfin" ? 0 : withoutMusic ? 2 : 3, typed.Count);
        Assert.All(typed, request =>
        {
            Assert.Contains("Recursive=true", request.PathAndQuery, StringComparison.Ordinal);
            Assert.DoesNotContain($"ParentId={FakeMediaServer.HomeVideosLibraryId}", request.PathAndQuery, StringComparison.Ordinal);
        });
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Recently_added_keeps_the_servers_order_when_episodes_come_grouped_as_their_show(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("grouped-latest", GroupLevels.User);
        // The show has the newest episode but was itself added long ago; the other show's episode is newer than the show.
        app.Fake.GroupedLatest = true;

        var compat = await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/recent");
        var (_, body) = await GetAsync(user, $"/homepage/{type}/recent");

        compat.AssertSuccess(null);
        Assert.Equal([FakeMediaServer.NewMovieId, FakeMediaServer.SeriesId, FakeMediaServer.OtherEpisodeId, FakeMediaServer.AlbumId, FakeMediaServer.OlderMovieId],
            compat.Data.GetProperty("content").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.Equal([FakeMediaServer.SeriesId, FakeMediaServer.OtherEpisodeId],
            JsonElement.Parse(body).GetProperty("tv").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
    }

    [Fact]
    public async Task A_data_route_is_allowed_and_served_from_one_settings_snapshot()
    {
        var hook = new SaveAfterSectionRead();
        using var app = new MediaTestApp("emby", services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(hook)));
        await app.SetUpAsync();
        using var user = await app.ClientAsync("snapshot", GroupLevels.User);
        // An admin saves another key right after the request read the widget's settings.
        hook.Arm(EmbySettings.Section, () => app.SetKeyAsync("synthetic-moved-key"));

        var (status, body) = await GetAsync(user, "/homepage/emby/streams");
        await hook.Saved!;

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(JsonElement.Parse(body).GetProperty("items").EnumerateArray());
        Assert.All(app.Fake.Requests, request => Assert.Equal(FakeMediaServer.ApiKey, request.Key));
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Live_tv_is_never_shown_as_playing_even_when_its_item_passes_the_library_check(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync(settings => settings.LibraryUser = string.Empty);
        using var user = await app.ClientAsync("live", GroupLevels.User);

        var (status, body) = await GetAsync(user, $"/homepage/{type}/streams");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([FakeMediaServer.EpisodeId, FakeMediaServer.HiddenMovieId],
            JsonElement.Parse(body).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("ratingKey").GetString()));
        Assert.DoesNotContain("Channel 5", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Evening Film", body, StringComparison.Ordinal);
        // Left out before the library check, so the server isn't even asked about them.
        Assert.Equal(0, app.Fake.Count($"/Items/{FakeMediaServer.LiveChannelId}/Ancestors"));
        Assert.Equal(0, app.Fake.Count($"/Items/{FakeMediaServer.LiveProgramId}/Ancestors"));
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Metadata_needs_an_item_id_and_hides_items_the_library_account_cant_see(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("meta", GroupLevels.User);
        var path = $"/api/v2/homepage/{type}/metadata";

        var found = await CompatCalls.PostAsync(user, path, new { key = FakeMediaServer.NewMovieId });
        var hidden = await CompatCalls.PostAsync(user, path, new { key = FakeMediaServer.HiddenMovieId });

        found.AssertSuccess(null);
        var metadata = Assert.Single(found.Data.GetProperty("content").EnumerateArray()).GetProperty("metadata");
        Assert.Equal(("A test.", "7.5", "2024-06-01", "2024", "Test Studio", "Only a test"), (metadata.GetProperty("summary").GetString(),
            metadata.GetProperty("rating").GetString(), metadata.GetProperty("originallyAvailableAt").GetString(), metadata.GetProperty("year").GetString(),
            metadata.GetProperty("studio").GetString(), metadata.GetProperty("tagline").GetString()));
        Assert.Equal(["Drama"], metadata.GetProperty("genres").EnumerateArray().Select(genre => genre.GetString()));
        Assert.Equal("Ann Example", Assert.Single(metadata.GetProperty("actors").EnumerateArray()).GetProperty("name").GetString());
        hidden.AssertSuccess(null);
        Assert.Equal(0, hidden.Data.GetProperty("content").GetArrayLength());

        var requests = app.Fake.Requests.Count;
        (await CompatCalls.PostAsync(user, path, new { })).AssertError(HttpStatusCode.UnprocessableEntity, $"{app.Title} Metadata key is not defined");
        (await CompatCalls.PostAsync(user, path, new { key = "../Sessions" })).AssertError(HttpStatusCode.UnprocessableEntity, $"{app.Title} Metadata key is invalid");
        Assert.Equal(requests, app.Fake.Requests.Count);

        // Past the item gate, but no block for this group: refused before the server is asked.
        await app.SetUpAsync(settings =>
        {
            settings.StreamsGroupId = GroupLevels.CoAdmin;
            settings.Recent = false;
        });
        (await CompatCalls.PostAsync(user, path, new { key = FakeMediaServer.NewMovieId })).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        Assert.Equal(requests, app.Fake.Requests.Count);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Requests_from_another_site_never_reach_the_server(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("csrf", GroupLevels.User);

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, $"/homepage/{type}/streams", "cross-site")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, $"/homepage/{type}/recent", "same-site")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(user, $"/homepage/{type}/streams", homepageHeader: false)).Status);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/api/v2/homepage/{type}/streams", UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var compat = await CompatCalls.SendAsync(user, request);
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v2/homepage/{type}/metadata", UriKind.Relative))
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { key = FakeMediaServer.NewMovieId }),
        };
        post.Headers.Add("Origin", "https://elsewhere.example");
        var metadata = await CompatCalls.SendAsync(user, post);
        // An <img> on another site only ever gets what's cached, and these widgets re-check cached art, so not even that.
        var image = await ImageAsync(user, type, FakeMediaServer.NewMovieId, fetchSite: "cross-site");

        Assert.Equal(HttpStatusCode.Unauthorized, compat.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, metadata.Status);
        Assert.Equal(HomepageImages.Placeholder, image);
        Assert.Empty(app.Fake.Requests);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Artwork_comes_only_for_items_the_library_account_sees(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var user = await app.ClientAsync("art", GroupLevels.User);

        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.SeriesId, "Backdrop"));
        // Another size of the same item: the visibility answer is kept.
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.SeriesId));
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, FakeMediaServer.HiddenMovieId));
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, "../../Sessions"));
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, "https://elsewhere.example/a.jpg"));

        var images = app.Fake.Requests.Where(request => request.PathAndQuery.Contains("/Images/", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, images.Count);
        Assert.StartsWith($"{(type == "jellyfin" ? "/jellyfin" : string.Empty)}/Items/{FakeMediaServer.SeriesId}/Images/Backdrop?maxWidth=200&maxHeight=300",
            images[0].PathAndQuery, StringComparison.Ordinal);
        Assert.All(images, request => Assert.Equal(FakeMediaServer.ApiKey, request.Key));
        Assert.Equal(2, app.Fake.Requests.Count(request => request.PathAndQuery.Contains("/Ancestors", StringComparison.Ordinal)));

        // Nobody in the caller's group may see a block: refused before the server is asked.
        await app.SetUpAsync(settings =>
        {
            settings.StreamsGroupId = GroupLevels.CoAdmin;
            settings.RecentGroupId = GroupLevels.CoAdmin;
        });
        var before = app.Fake.Requests.Count;
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, FakeMediaServer.NewMovieId));
        Assert.Equal(before, app.Fake.Requests.Count);
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Cached_artwork_is_rechecked_and_never_served_for_another_server(string type)
    {
        using var app = new MediaTestApp(type);
        // Cached while the first administrator's view was shown.
        await app.SetUpAsync(settings => settings.LibraryUser = string.Empty);
        using var user = await app.ClientAsync("art-cache", GroupLevels.User);
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.HiddenMovieId));
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.NewMovieId));

        // Now "kid" is shown, who can't see the home video: its cached copy isn't served.
        await app.SetUpAsync();
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, FakeMediaServer.HiddenMovieId));
        Assert.Equal(FakeMediaServer.Jpeg, await ImageAsync(user, type, FakeMediaServer.NewMovieId));
        Assert.Equal(2, app.Fake.Requests.Count(request => request.PathAndQuery.Contains("/Images/", StringComparison.Ordinal)));

        // Another key is another server (keys are made per server): what the old one's artwork was cached as never shows.
        await app.SetKeyAsync("synthetic-other-server-key");
        Assert.Equal(HomepageImages.Placeholder, await ImageAsync(user, type, FakeMediaServer.NewMovieId));
    }

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task The_card_renders_only_the_blocks_the_caller_may_see_on_the_intervals_shared_with_plex(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync(settings => settings.RecentGroupId = GroupLevels.CoAdmin, shared: plex =>
        {
            plex.StreamRefreshMs = 30_000;
            plex.RecentRefreshMs = 120_000;
        });
        using var user = await app.ClientAsync("card", GroupLevels.User);
        using var coAdmin = await app.ClientAsync("card-co", GroupLevels.CoAdmin);

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var adminPage = await coAdmin.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var (status, data) = await GetAsync(user, $"/homepage/data/{type}");

        Assert.Contains($"data-hp-src=\"/homepage/{type}/streams\" data-hp-interval=\"30000\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain($"/homepage/{type}/recent", page, StringComparison.Ordinal);
        Assert.Contains($"data-hp-src=\"/homepage/{type}/recent\" data-hp-interval=\"120000\"", adminPage, StringComparison.Ordinal);
        Assert.Contains("css/widgets/plex", page, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.OK, "{}"), (status, data));
        Assert.Empty(app.Fake.Requests);
    }
}
