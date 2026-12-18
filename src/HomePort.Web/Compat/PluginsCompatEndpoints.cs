using HomePort.Data;
using HomePort.Web.Plugins.Speedtest;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr-compatible plugin routes, docs/spec/api/plugins.md: the plugin list and the SpeedTest settings form.
/// HomePort lists the plugins it has (Bookmark and SpeedTest); the others aren't installed.
/// </summary>
internal static class PluginsCompatEndpoints
{
    public static RouteGroupBuilder MapPluginsCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/plugins", (HttpContext http, SettingsStore settings) => ListAsync(http, settings, null));
        api.MapGet("/plugins/enabled", (HttpContext http, SettingsStore settings) => ListAsync(http, settings, true));
        api.MapGet("/plugins/disabled", (HttpContext http, SettingsStore settings) => ListAsync(http, settings, false));
        api.MapGet("/plugins/speedtest/settings", SpeedtestSettingsAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        return api;
    }

    private static async Task<IResult> ListAsync(HttpContext http, SettingsStore settings, bool? enabled)
    {
        var cancellationToken = http.RequestAborted;
        var bookmarks = await settings.GetAsync<BookmarkPluginFlag>(BookmarkPluginFlag.Section, cancellationToken);
        var speedtest = await settings.GetAsync<SpeedtestSettings>(SpeedtestSettings.Section, cancellationToken);
        var plugins = new Dictionary<string, object>();
        if (enabled is null || enabled == bookmarks.PluginEnabled)
        {
            plugins["Bookmark"] = Describe("Bookmark", "BOOKMARK", "BOOKMARK", homepage: true, api: false, bookmarks.PluginEnabled);
        }

        if (enabled is null || enabled == speedtest.Enabled)
        {
            plugins["SpeedTest"] = Describe("SpeedTest", "SPEEDTEST", null, homepage: false, api: "api/v2/plugins/speedtest/settings", speedtest.Enabled);
        }

        return OrganizrResponse.Success(plugins);
    }

    /// <summary>One plugin's entry. <c>dbPrefix</c> is only there for a plugin with tables of its own, as in Organizr.</summary>
    private static Dictionary<string, object?> Describe(string name, string prefix, string? dbPrefix, bool homepage, object api, bool enabled)
    {
        var plugin = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["author"] = "HomePort",
            ["category"] = "Utilities",
            ["link"] = "https://github.com/joshlove007/HomePort",
            ["version"] = "1.0.0",
            ["license"] = "personal,business",
            ["idPrefix"] = prefix,
            ["configPrefix"] = prefix,
            ["image"] = null,
            ["settings"] = true,
            ["bind"] = true,
            ["homepage"] = homepage,
            ["api"] = api,
            ["enabled"] = enabled,
        };
        if (dbPrefix is not null)
        {
            plugin["dbPrefix"] = dbPrefix;
        }

        return plugin;
    }

    /// <summary>The settings form for <c>SPEEDTEST-Auth-include</c>: one select listing every group.</summary>
    private static async Task<IResult> SpeedtestSettingsAsync(HttpContext http, HomePortDb db, SettingsStore settings)
    {
        var cancellationToken = http.RequestAborted;
        var speedtest = await settings.GetAsync<SpeedtestSettings>(SpeedtestSettings.Section, cancellationToken);
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).Select(g => new { name = g.Name, value = g.Id }).ToListAsync(cancellationToken);
        return OrganizrResponse.Success(new Dictionary<string, object>
        {
            ["Options"] = new object[]
            {
                new
                {
                    type = "select",
                    name = "SPEEDTEST-Auth-include",
                    label = "Minimum group to run the speed test",
                    value = speedtest.MenuGroupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    options = groups,
                },
            },
        });
    }

    /// <summary>The one property of the bookmarks section (docs/import.md, <c>bookmarks.pluginEnabled</c>) the list needs.</summary>
    private sealed class BookmarkPluginFlag
    {
        public const string Section = "bookmarks";

        public bool PluginEnabled { get; set; }
    }
}
