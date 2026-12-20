using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Plugins;
using HomePort.Web.Plugins.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Plugins;

/// <summary>The Plugins page: one menu entry listing every plugin with its switch and status, each settings page under it.</summary>
public sealed class PluginsPageTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public PluginsPageTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void Every_plugin_settings_page_is_under_the_plugins_page_and_listed_on_it()
    {
        var pages = AdminNav.Items.Where(item => item.Parent == PluginsPage.Path).Select(item => item.Href).Order().ToList();

        Assert.Equal(PluginList.All.Select(plugin => plugin.Href).Order(), pages);
        Assert.Equal(6, pages.Count);
        Assert.All(AdminNav.Items.Where(item => item.Parent == PluginsPage.Path), item => Assert.Equal("Plugins", item.Group));
        Assert.Single(AdminNav.Arrange(AdminNav.Items).Single(group => group.Group == "Plugins").Items);
    }

    [Fact]
    public async Task The_page_lists_each_plugin_with_its_switch_status_and_settings_link()
    {
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(ChatSettings.Section, new ChatSettings { Enabled = true }, Cancel));
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("plugins-page-co", GroupLevels.CoAdmin));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("plugins-page-user", GroupLevels.User));

        using var response = await coAdmin.GetAsync(new Uri(PluginsPage.Path, UriKind.Relative), Cancel);
        var html = await response.Content.ReadAsStringAsync(Cancel);
        using var denied = await user.GetAsync(new Uri(PluginsPage.Path, UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(PluginList.All.Count, Regex.Count(html, "class=\"hp-list-title\" href=\"/admin/plugins/"));
        Assert.All(PluginList.All, plugin => Assert.Contains($"href=\"{plugin.Href}\"", html, StringComparison.Ordinal));
        Assert.Contains("aria-label=\"Chat on\"", html, StringComparison.Ordinal);
        Assert.Matches("hp-status hp-status-ok\"[^>]*>On<span class=\"hp-status-detail\"> · \\d+ messages?</span>", html);
        Assert.Contains("hp-status hp-status-off", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_switch_changes_only_the_plugins_on_off_value_and_is_audited()
    {
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(
            ChatSettings.Section, new Dictionary<string, object> { ["enabled"] = false, ["messageLoadLimit"] = 42, ["pusherKey"] = "kept as it was" }, Cancel));
        var chat = PluginList.Find("/admin/plugins/chat")!;

        Assert.Null(await SetAsync(chat, "Chat", true));

        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var saved = await store.GetAsync<Dictionary<string, System.Text.Json.Nodes.JsonNode?>>(ChatSettings.Section, Cancel);
        Assert.True(saved["enabled"]!.GetValue<bool>());
        Assert.Equal(42, saved["messageLoadLimit"]!.GetValue<int>());
        Assert.Equal("kept as it was", saved["pusherKey"]!.GetValue<string>());
        var audit = await scope.ServiceProvider.GetRequiredService<HomePortDb>().AuditLog.OrderByDescending(entry => entry.Id).FirstAsync(Cancel);
        Assert.Equal("chat.settings", audit.Action);
        Assert.Equal("Chat: turned on", audit.Detail);
    }

    [Fact]
    public async Task A_section_that_cannot_be_read_is_left_alone()
    {
        await _factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(row => row.Name == "shuckstop").ExecuteDeleteAsync(Cancel);
            db.Settings.Add(new SettingsSection { Name = "shuckstop", Json = "[1, 2, 3]", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        var error = await SetAsync(PluginList.Find("/admin/plugins/shuckstop")!, "ShuckStop", true);

        Assert.Equal((int)HttpStatusCode.Conflict, error?.Status);
        await _factory.UpdateAsync(async db => Assert.Equal("[1, 2, 3]", (await db.Settings.SingleAsync(row => row.Name == "shuckstop", Cancel)).Json));
    }

    private async Task<AdminError?> SetAsync(PluginEntry plugin, string name, bool enabled)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        return await AdminWrite.RunAsync(db, () => PluginList.SetEnabledAsync(
            scope.ServiceProvider, new CurrentUser(null, "plugins-admin", GroupLevels.CoAdmin, null), plugin, name, enabled, Cancel), Cancel);
    }
}
