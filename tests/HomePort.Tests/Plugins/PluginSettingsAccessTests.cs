using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.Invites;
using HomePort.Web.Plugins.ShuckStop;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Plugins;

/// <summary>
/// The plugins' settings pages are open to Co-Admins, but where requests and email go and who may use a plugin are an
/// Admin's (as in the config API): a Co-Admin's save keeps them. Also the config API's handling of the services list.
/// </summary>
public sealed class PluginSettingsAccessTests : IClassFixture<HomePortFactory>
{
    private const string AdminItems = """[{"name":"Plex","uuid":"admin-check","internalURL":"http://plex.example.test/","externalURL":"","enabled":true}]""";

    private static readonly CurrentUser Admin = new(1, "plugin-admin", GroupLevels.Admin, null);
    private static readonly CurrentUser CoAdmin = new(2, "plugin-coadmin", GroupLevels.CoAdmin, null);

    private readonly HomePortFactory _factory;

    public PluginSettingsAccessTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_co_admin_keeps_who_may_make_invites()
    {
        await SaveAsync(InvitesSettings.Section, new InvitesSettings { Enabled = true, ManageGroupId = GroupLevels.Admin, MaximumInvites = 2, AllowDelete = false });

        var error = await WithScopeAsync(services => InvitesAdmin.SaveAsync(services, CoAdmin,
            new InvitesSettings { Enabled = true, ManageGroupId = GroupLevels.User, MaximumInvites = 0, AllowDelete = true, ExpiryDays = 3 }, Cancel));
        var saved = await ReadAsync<InvitesSettings>(InvitesSettings.Section);

        Assert.Null(error);
        Assert.Equal((GroupLevels.Admin, 2, false, 3), (saved.ManageGroupId, saved.MaximumInvites, saved.AllowDelete, saved.ExpiryDays));
        await WithScopeAsync(services => InvitesAdmin.SaveAsync(services, Admin, new InvitesSettings { Enabled = true, ManageGroupId = GroupLevels.User }, Cancel));
        Assert.Equal(GroupLevels.User, (await ReadAsync<InvitesSettings>(InvitesSettings.Section)).ManageGroupId);
    }

    [Fact]
    public async Task A_co_admin_keeps_who_may_chat()
    {
        await SaveAsync(ChatSettings.Section, new ChatSettings { Enabled = true, GroupId = GroupLevels.Admin });

        var error = await WithScopeAsync(services => ChatAdmin.SaveAsync(AdminCall.ForPage(services, CoAdmin),
            new ChatSettings { Enabled = true, GroupId = GroupLevels.User, RetentionDays = 30 }, Cancel));
        var saved = await ReadAsync<ChatSettings>(ChatSettings.Section);

        Assert.Null(error);
        Assert.Equal((GroupLevels.Admin, 30), (saved.GroupId, saved.RetentionDays));
    }

    [Fact]
    public async Task A_co_admin_keeps_the_ping_server_the_services_and_who_may_run_them()
    {
        await SaveAsync(HealthChecksPluginSettings.Section, new HealthChecksPluginSettings
        {
            Enabled = true, PingUrl = "https://ping.example.test/", Items = AdminItems, RunGroupId = GroupLevels.Admin,
        });
        HealthCheckItem[] scanner = [new() { Name = "Scan", Uuid = "x", InternalUrl = "http://192.168.1.1:22/" }];

        var error = await WithScopeAsync(services => HealthChecksPluginAdmin.SaveAsync(services, CoAdmin, new HealthChecksPluginSettings
        {
            Enabled = true, PingUrl = "https://attacker.example.test/", RunGroupId = GroupLevels.User, ForbiddenIsUp = true, CronEnabled = true, CronSchedule = "0 * * * *",
        }, scanner, Cancel));
        var saved = await ReadAsync<HealthChecksPluginSettings>(HealthChecksPluginSettings.Section);

        Assert.Null(error);
        Assert.Equal(("https://ping.example.test/", AdminItems, GroupLevels.Admin), (saved.PingUrl, saved.Items, saved.RunGroupId));
        Assert.Equal((true, true, "0 * * * *"), (saved.ForbiddenIsUp, saved.CronEnabled, saved.CronSchedule));
    }

    [Fact]
    public async Task An_admin_saving_another_field_keeps_the_services()
    {
        await SaveAsync(HealthChecksPluginSettings.Section, new HealthChecksPluginSettings
        {
            Enabled = true, PingUrl = "https://ping.example.test/", Items = AdminItems, RunGroupId = GroupLevels.CoAdmin,
        });
        var stored = await ReadAsync<HealthChecksPluginSettings>(HealthChecksPluginSettings.Section);

        // What the page loads, then saves after only the 403 switch changed.
        var (form, items) = HealthChecksPluginAdmin.FormFor(stored, Admin);
        form.ForbiddenIsUp = true;
        var error = await WithScopeAsync(services => HealthChecksPluginAdmin.SaveAsync(services, Admin, form, items, Cancel));
        var saved = await ReadAsync<HealthChecksPluginSettings>(HealthChecksPluginSettings.Section);

        Assert.Equal(AdminItems, stored.Items);
        Assert.Null(error);
        Assert.True(saved.ForbiddenIsUp);
        Assert.Equal(("Plex", "admin-check"), (Assert.Single(HealthCheckItem.Parse(saved.Items)).Name, HealthCheckItem.Parse(saved.Items)[0].Uuid));
    }

    [Fact]
    public async Task A_co_admin_keeps_the_deal_list_address_and_the_recipients()
    {
        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings { Enabled = true, FeedUrl = "https://deals.example.test/feed.json", Emails = "owner@example.test" });

        var error = await WithScopeAsync(services => ShuckStopAdmin.SaveAsync(services, CoAdmin, new ShuckStopSettings
        {
            Enabled = true, FeedUrl = "http://10.0.0.5:6379/", Emails = "someone-else@example.test", Easystore = true,
        }, Cancel));
        var saved = await ReadAsync<ShuckStopSettings>(ShuckStopSettings.Section);

        Assert.Null(error);
        Assert.Equal(("https://deals.example.test/feed.json", "owner@example.test", true), (saved.FeedUrl, saved.Emails, saved.Easystore));
    }

    [Fact]
    public async Task Check_ids_are_only_shown_to_admins()
    {
        const string Id = "0b1c2d3e-0000-4000-8000-00000000abcd";
        await SaveAsync(HealthChecksPluginSettings.Section, new HealthChecksPluginSettings
        {
            Enabled = true,
            PingUrl = "https://ping.example.test/",
            Items = $$"""[{"name":"Plex","uuid":"{{Id}}","internalURL":"http://plex.example.test/","enabled":true},{"Name":"Old","UUID":"{{Id}}"}]""",
        });
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("hc-coadmin"), GroupLevels.CoAdmin));
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("hc-admin"), GroupLevels.Admin));

        var seen = new List<string>
        {
            (await CompatCalls.GetAsync(coAdmin, "/api/v2/config")).Data.GetRawText(),
            (await CompatCalls.GetAsync(coAdmin, $"/api/v2/config/{HealthCheckItem.ConfigKey}")).Data.GetRawText(),
            (await CompatCalls.GetAsync(coAdmin, "/api/v2/config/search/HEALTHCHECKS")).Data.GetRawText(),
            (await CompatCalls.GetAsync(coAdmin, "/api/v2/plugins/healthchecks/settings")).Data.GetRawText(),
        };
        var adminView = (await CompatCalls.GetAsync(admin, $"/api/v2/config/{HealthCheckItem.ConfigKey}")).Data.GetString();

        Assert.All(seen, text => Assert.DoesNotContain(Id, text, StringComparison.Ordinal));
        Assert.Contains("plex.example.test", seen[1], StringComparison.Ordinal);
        Assert.Contains(Id, adminView, StringComparison.Ordinal);
        // The admin page shows what ItemsFor gives (its fields aren't in the prerendered HTML).
        var stored = await ReadAsync<HealthChecksPluginSettings>(HealthChecksPluginSettings.Section);
        Assert.All(HealthChecksPluginAdmin.ItemsFor(stored, CoAdmin), item => Assert.Equal(SecretStore.Masked, item.Uuid));
        Assert.All(HealthChecksPluginAdmin.ItemsFor(stored, Admin), item => Assert.Equal(Id, item.Uuid));
    }

    [Fact]
    public async Task A_stored_group_a_co_admin_cant_change_doesnt_block_their_saves()
    {
        await SaveAsync(InvitesSettings.Section, new InvitesSettings { Enabled = true, ManageGroupId = GroupLevels.AnySignedIn });
        await SaveAsync(ChatSettings.Section, new ChatSettings { Enabled = true, GroupId = 77 });
        await SaveAsync(HealthChecksPluginSettings.Section, new HealthChecksPluginSettings { Enabled = true, RunGroupId = GroupLevels.Guest });

        Assert.Null(await WithScopeAsync(services => InvitesAdmin.SaveAsync(services, CoAdmin, new InvitesSettings { ExpiryDays = 9 }, Cancel)));
        Assert.Null(await WithScopeAsync(services => ChatAdmin.SaveAsync(AdminCall.ForPage(services, CoAdmin), new ChatSettings { RetentionDays = 9 }, Cancel)));
        Assert.Null(await WithScopeAsync(services => HealthChecksPluginAdmin.SaveAsync(services, CoAdmin, new HealthChecksPluginSettings { ForbiddenIsUp = true }, [], Cancel)));
        Assert.Equal((9, GroupLevels.AnySignedIn), ((await ReadAsync<InvitesSettings>(InvitesSettings.Section)).ExpiryDays, (await ReadAsync<InvitesSettings>(InvitesSettings.Section)).ManageGroupId));
        Assert.Equal(9, (await ReadAsync<ChatSettings>(ChatSettings.Section)).RetentionDays);
        Assert.True((await ReadAsync<HealthChecksPluginSettings>(HealthChecksPluginSettings.Section)).ForbiddenIsUp);

        // An admin changing it must pick a group the plugin accepts.
        var refused = await WithScopeAsync(services => InvitesAdmin.SaveAsync(services, Admin, new InvitesSettings { ExpiryDays = 7, ManageGroupId = GroupLevels.Guest }, Cancel));
        Assert.Equal(422, refused?.Status);
    }

    [Theory]
    [InlineData("INVITES-Auth-include", 998)]
    [InlineData("INVITES-Auth-include", 999)]
    [InlineData("INVITES-Auth-include", 77)]
    [InlineData("HEALTHCHECKS-Auth-include", 999)]
    [InlineData("HEALTHCHECKS-Auth-include", 77)]
    [InlineData("CHAT-Auth-include", 999)]
    public async Task The_config_api_refuses_who_may_groups_the_pages_wouldnt_accept(string key, int group)
    {
        using var admin = await Confirmed.ClientAsync(_factory, await _factory.AddUserAsync(CompatCalls.Unique("grp-admin"), GroupLevels.Admin));

        var accepted = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [key] = "4" });
        var refused = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [key] = group.ToString(System.Globalization.CultureInfo.InvariantCulture) });

        refused.AssertError(HttpStatusCode.UnprocessableEntity, $"{key} is invalid");
        accepted.AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task The_config_api_keeps_a_services_array_as_json_and_refuses_unusable_ones()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("cfg-admin"), GroupLevels.Admin));
        var services = new JsonArray(
            new JsonObject { ["name"] = "Plex", ["uuid"] = "0b1c2d3e-0000-4000-8000-000000000001", ["internalURL"] = "http://plex.example.test/" },
            new JsonObject { ["name"] = "Seerr", ["uuid"] = "key/seerr", ["internalURL"] = "http://seerr.example.test/", ["enabled"] = false });

        var saved = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [HealthCheckItem.ConfigKey] = services });
        var stored = HealthCheckItem.Parse((await ReadAsync<HealthChecksPluginSettings>(HealthChecksPluginSettings.Section)).Items);
        var withPassword = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject
        {
            [HealthCheckItem.ConfigKey] = new JsonArray(new JsonObject { ["name"] = "Bad", ["uuid"] = "x", ["internalURL"] = "http://user:pass@nas.example.test/" }),
        });
        var notObjects = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [HealthCheckItem.ConfigKey] = new JsonArray("a", "b") });
        var notJson = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [HealthCheckItem.ConfigKey] = "Plex,Seerr" });
        var twoSpellings = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject
        {
            [HealthCheckItem.ConfigKey] = """[{"name":"Plex","uuid":"one-id","UUID":"two-id","internalURL":"http://plex.example.test/"}]""",
        });

        saved.AssertSuccess("Config items updated");
        Assert.Equal([("Plex", true), ("Seerr", false)], stored.Select(item => (item.Name, item.Enabled)));
        foreach (var refused in new[] { withPassword, notObjects, notJson, twoSpellings })
        {
            refused.AssertError(HttpStatusCode.UnprocessableEntity, $"{HealthCheckItem.ConfigKey} is invalid");
        }

        Assert.Equal(2, HealthCheckItem.Parse((await ReadAsync<HealthChecksPluginSettings>(HealthChecksPluginSettings.Section)).Items).Count);
    }

    private Task SaveAsync<T>(string section, T value)
        where T : class =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(section, value, Cancel));

    private Task<T> ReadAsync<T>(string section)
        where T : class, new() =>
        _factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<T>(section, Cancel));

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }
}
