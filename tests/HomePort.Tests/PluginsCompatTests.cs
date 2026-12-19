using System.Net;
using HomePort.Data;
using HomePort.Web.Plugins.Speedtest;

namespace HomePort.Tests;

public sealed class PluginsCompatTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Plugin_list_is_public_and_filters_by_enabled()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System)
            .SaveAsync(SpeedtestSettings.Section, new SpeedtestSettings { Enabled = true }, Ct));
        using var guest = factory.AnonymousClient();

        var all = await CompatCalls.GetAsync(guest, "/api/v2/plugins");
        var enabled = await CompatCalls.GetAsync(guest, "/api/v2/plugins/enabled");
        var disabled = await CompatCalls.GetAsync(guest, "/api/v2/plugins/disabled");

        all.AssertSuccess(null);
        Assert.False(all.Data.GetProperty("Bookmark").GetProperty("enabled").GetBoolean());
        Assert.True(all.Data.GetProperty("SpeedTest").GetProperty("enabled").GetBoolean());
        Assert.Equal("SPEEDTEST", all.Data.GetProperty("SpeedTest").GetProperty("configPrefix").GetString());
        Assert.Equal("api/v2/plugins/speedtest/settings", all.Data.GetProperty("SpeedTest").GetProperty("api").GetString());
        // Only a plugin with tables of its own has a dbPrefix, as in Organizr.
        Assert.Equal("BOOKMARK", all.Data.GetProperty("Bookmark").GetProperty("dbPrefix").GetString());
        Assert.False(all.Data.GetProperty("SpeedTest").TryGetProperty("dbPrefix", out _));
        Assert.Equal(["SpeedTest"], enabled.Data.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["Bookmark", "Chat", "HealthChecks", "Invites", "ShuckStop"], disabled.Data.EnumerateObject().Select(p => p.Name));
        Assert.Equal("api/v2/plugins/shuck-stop/settings", all.Data.GetProperty("ShuckStop").GetProperty("api").GetString());
    }

    [Fact]
    public async Task Speedtest_settings_form_lists_every_group_for_co_admins_only()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System)
            .SaveAsync(SpeedtestSettings.Section, new SpeedtestSettings { MenuGroupId = GroupLevels.PowerUser }, Ct));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("form-coadmin", GroupLevels.CoAdmin));
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("form-user", GroupLevels.User));

        var form = await CompatCalls.GetAsync(coAdmin, "/api/v2/plugins/speedtest/settings");
        var denied = await CompatCalls.GetAsync(user, "/api/v2/plugins/speedtest/settings");

        form.AssertSuccess(null);
        var option = Assert.Single(form.Data.GetProperty("Options").EnumerateArray());
        Assert.Equal("select", option.GetProperty("type").GetString());
        Assert.Equal("SPEEDTEST-Auth-include", option.GetProperty("name").GetString());
        Assert.Equal("3", option.GetProperty("value").GetString());
        Assert.Equal(
            [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.SuperUser, GroupLevels.PowerUser, GroupLevels.User, GroupLevels.Guest],
            option.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetInt32()));
        Assert.Equal("Admin", option.GetProperty("options")[0].GetProperty("name").GetString());
        denied.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }
}
