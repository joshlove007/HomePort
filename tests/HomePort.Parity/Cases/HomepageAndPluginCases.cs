using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>compatibility.md §E #50-60 and 64: homepage items, plugins and the blacklist page.</summary>
public sealed class HomepageAndPluginCases(ParityEnvironment env)
{
    [ParityFact(Skip = "Case 50 needs homepagePlexEnabled on, which would change case 51 for every other test; give it its own install first.")]
    public void Case50_plex_streams_refuse_users_above_the_item_level()
    {
    }

    [ParityFact]
    public async Task Case51_disabled_item_is_409()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/homepage/plex/streams") with { WithApiKey = true });

        Assert.Equal(409, result.HomePort.Status);
        Assert.Equal("homepagePlexEnabled module is not enabled", result.HomePort.Value("response.message"));
    }

    [ParityFact(Skip = "Case 52 needs a fake Plex server in the harness.")]
    public void Case52_plex_recent_items_sorted_by_date()
    {
    }

    [ParityFact(Skip = "Case 53 needs the SpeedTest plugin enabled and a recorded result.")]
    public void Case53_speedtest_data_shows_the_latest_result()
    {
    }

    [ParityFact(Skip = "Case 54 needs a fake UniFi controller in the harness.")]
    public void Case54_unifi_data_lists_subsystems()
    {
    }

    [ParityFact(Skip = "Case 55 needs a fake qBittorrent in the harness.")]
    public void Case55_qbittorrent_hides_seeding_torrents()
    {
    }

    [ParityFact(Skip = "Case 56 needs BOOKMARK-enabled on and seeded bookmarks, which would change case 58; give it its own install first.")]
    public void Case56_bookmark_page_filters_by_group()
    {
    }

    [ParityFact(Skip = "Case 57 needs BOOKMARK-enabled on, which would change case 58; give it its own install first.")]
    public void Case57_bookmark_colour_must_be_hex()
    {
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
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/plugins"));

        var plugins = Assert.IsType<JsonObject>(result.HomePort.Node("response.data"));
        Assert.NotNull(plugins["Bookmark"]?["enabled"]);
        Assert.NotNull(plugins["SpeedTest"]?["enabled"]);
    }

    [ParityFact(Skip = "Case 60 needs the SpeedTest plugin's static test endpoints on both sides.")]
    public void Case60_speedtest_garbage_is_uncompressed_binary()
    {
    }

    [ParityFact(Skip = "Case 64 covers the IP blacklist page, a Later feature.")]
    public void Case64_blacklisted_client_gets_the_block_page()
    {
    }
}
