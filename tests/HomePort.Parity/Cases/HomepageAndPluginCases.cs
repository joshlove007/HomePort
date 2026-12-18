using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>compatibility.md §E #50-60 and 64: homepage items, plugins and the blacklist page.</summary>
public sealed class HomepageAndPluginCases(ParityEnvironment env)
{
    [ParityFact]
    public async Task Case50_plex_streams_refuse_users_above_the_item_level()
    {
        // The streams sub-item needs its own switch (api/homepage.md); homepagePlexAuth stays at its default, 1 (Co-Admin),
        // and alice is 4.
        var on = new Dictionary<string, object> { ["homepagePlexEnabled"] = true, ["homepagePlexStreams"] = true };
        var off = new Dictionary<string, object> { ["homepagePlexEnabled"] = false, ["homepagePlexStreams"] = false };
        await env.WithConfigAsync(on, off, async () =>
        {
            var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/homepage/plex/streams") with { As = "alice" });

            Assert.Equal(401, result.HomePort.Status);
            Assert.Equal("User not approved to view this homepage item", result.HomePort.Value("response.message"));
        });
    }

    [ParityFact]
    public async Task Case51_disabled_item_is_409()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/homepage/plex/streams") with { WithApiKey = true });

        Assert.Equal(409, result.HomePort.Status);
        Assert.Equal("homepagePlexEnabled module is not enabled", result.HomePort.Value("response.message"));
    }

    [ParityFact(Skip = "Case 52 needs a fake Plex server that both the Organizr container and HomePort can reach.")]
    public void Case52_plex_recent_items_sorted_by_date()
    {
    }

    [ParityFact(Skip = "Case 53 needs a fake Speedtest-Tracker (homepage.md) that both the Organizr container and HomePort can reach.")]
    public void Case53_speedtest_data_shows_the_latest_result()
    {
    }

    [ParityFact(Skip = "Case 54 needs a fake UniFi controller that both the Organizr container and HomePort can reach.")]
    public void Case54_unifi_data_lists_subsystems()
    {
    }

    [ParityFact(Skip = "Case 55 needs a fake qBittorrent that both the Organizr container and HomePort can reach.")]
    public void Case55_qbittorrent_hides_seeding_torrents()
    {
    }

    [ParityFact]
    public async Task Case56_bookmark_page_filters_by_group()
    {
        await env.WithConfigAsync(Config("BOOKMARK-enabled", true), Config("BOOKMARK-enabled", false), async () =>
        {
            await using var bookmarks = await BookmarkSeed.CreateAsync(env);

            var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/plugins/bookmark/page") with { As = "alice" });

            // The markup isn't a compatibility surface (api/plugins.md); which bookmarks it lists is.
            Assert.Equal(200, result.HomePort.Status);
            foreach (var page in new[] { result.HomePort, result.Baseline })
            {
                var html = page.Value("response.data") ?? "";
                Assert.True(html.Contains(bookmarks.ForUsers, StringComparison.Ordinal), $"{page.Target}: {bookmarks.ForUsers} is missing.");
                Assert.False(html.Contains(bookmarks.ForCoAdmins, StringComparison.Ordinal), $"{page.Target}: {bookmarks.ForCoAdmins} is shown to alice.");
                Assert.False(html.Contains(bookmarks.Disabled, StringComparison.Ordinal), $"{page.Target}: {bookmarks.Disabled} is disabled but shown.");
            }
        });
    }

    [ParityFact]
    public async Task Case57_bookmark_colour_must_be_hex()
    {
        await env.WithConfigAsync(Config("BOOKMARK-enabled", true), Config("BOOKMARK-enabled", false), async () =>
        {
            var request = ParityRequest.Post("/api/v2/plugins/bookmark/tabs") with
            {
                WithApiKey = true,
                Json = $$"""{"name":"Red{{FakeInstall.RandomText(6)}}","url":"https://red.example.test","image":"fontawesome::bookmark","background_color":"red","text_color":"#ffffff"}""",
            };

            var result = await env.AssertSameAsync(request);

            Assert.Equal(422, result.HomePort.Status);
            Assert.Equal("Tab background color is invalid", result.HomePort.Value("response.message"));
        });
    }

    [ParityFact]
    public async Task Case58_bookmark_routes_do_nothing_while_disabled()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/plugins/bookmark/tabs") with { WithApiKey = true }, new() { SameValues = ["response.data"] });

        Assert.Equal(200, result.HomePort.Status);
        Assert.Null(result.HomePort.Node("response.data"));
    }

    [ParityFact]
    public async Task Case59_plugin_list_is_public()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/plugins"), new() { Divergences = [KnownDivergences.LaterPlugins] });

        var plugins = Assert.IsType<JsonObject>(result.HomePort.Node("response.data"));
        Assert.NotNull(plugins["Bookmark"]?["enabled"]);
        Assert.NotNull(plugins["SpeedTest"]?["enabled"]);
    }

    [ParityFact]
    public async Task Case60_speedtest_garbage_is_uncompressed_binary()
    {
        // Organizr serves its test files to anyone; HomePort's live at /api/plugins/speedtest and need the plugin, a
        // signed-in caller within SPEEDTEST-Auth-include and speedtest.js's header (KnownDivergences.SpeedtestAccess).
        await env.WithConfigAsync(Config("SPEEDTEST-enabled", true), Config("SPEEDTEST-enabled", false), async () =>
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var organizr = await DownloadAsync(env.Fork, "/api/plugins/speedTest/misc/garbage.php?ckSize=2", null, cancellationToken);
            var homePort = await DownloadAsync(env.HomePort, "/api/plugins/speedtest/garbage?ckSize=2", await env.HomePort.SignInAsync("bob", cancellationToken), cancellationToken);
            var anonymous = await DownloadAsync(env.HomePort, "/api/plugins/speedtest/garbage?ckSize=2", null, cancellationToken);

            foreach (var (target, answer) in new[] { (env.Fork.Name, organizr), (env.HomePort.Name, homePort) })
            {
                Assert.True(answer.Status == 200, $"{target}: {answer.Status}");
                Assert.True(answer.MediaType == "application/octet-stream", $"{target}: {answer.MediaType}");
                Assert.True(answer.Encoding is null, $"{target}: compressed with {answer.Encoding}");
                Assert.True(answer.Length == 2 * 1024 * 1024, $"{target}: {answer.Length} bytes");
            }

            Assert.Equal(401, anonymous.Status);
        });
    }

    [ParityFact(Skip = "Case 64 covers the IP blacklist page, a Later feature.")]
    public void Case64_blacklisted_client_gets_the_block_page()
    {
    }

    private static Dictionary<string, object> Config(string key, object value) => new() { [key] = value };

    private static async Task<(int Status, string? MediaType, string? Encoding, long Length)> DownloadAsync(
        ParityTarget target, string path, string? cookies, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path.TrimStart('/'), UriKind.Relative));
        request.Headers.Add("Accept-Encoding", "gzip, deflate, br");
        request.Headers.Add(HomePort.Web.Plugins.Speedtest.SpeedtestAccess.ClientHeader, "1");
        if (cookies is not null)
        {
            request.Headers.Add("Cookie", cookies);
        }

        using var response = await target.Client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return ((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, response.Content.Headers.ContentEncoding.FirstOrDefault(), body.LongLength);
    }
}
