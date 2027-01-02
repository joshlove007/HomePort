using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Backups;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Dock;

/// <summary>HomePort starts and goes on with docked apps, or anything else, that can't be read, and loses nothing of it.</summary>
public sealed class DockUnreadableTests : IDisposable
{
    private const string Broken = """{"apps":{"1":{"origin":"https://one.example.com","grants":"theme","manifest":"{}"},"2":{"origin":"https://two.example.com","gated":"yes"},"3":{"origin":"https://three.example.com","gated":true},"4":null},"newer":1}""";

    private readonly HomePortFactory _factory = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    /// <summary>Every section HomePort has, in every shape an edit by hand could leave.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[[[]]]")]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("fields")]
    public async Task HomePort_starts_when_nothing_can_be_read(string shape)
    {
        var user = await _factory.AddUserAsync("starter", GroupLevels.Admin);
        var sections = typeof(DockApps).Assembly.GetTypes().Where(type => !type.IsGenericTypeDefinition)
            .Select(type => (Type: type, Field: type.GetField("Section", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)))
            .Where(pair => pair.Field is { IsLiteral: true } && pair.Field.FieldType == typeof(string))
            .Select(pair => (Name: (string)pair.Field!.GetRawConstantValue()!, pair.Type))
            .Concat(SettingsCheck.KnownSections.SelectMany(known => known.Select(type => (known.Key, type))))
            .Append((OidcProviderSettings.SectionFor("generic"), typeof(OidcProviderSettings)))
            .DistinctBy(section => section.Item1).ToList();
        Assert.Contains(sections, section => section.Item1 == TabFrameHints.Section);
        await _factory.UpdateAsync(async db =>
        {
            await db.Settings.ExecuteDeleteAsync(Ct);
            foreach (var (name, type) in sections)
            {
                db.Settings.Add(new SettingsSection { Name = name, Json = shape == "fields" ? Fields(type) : shape, Updated = DateTime.UtcNow });
            }

            await db.SaveChangesAsync(Ct);
        });

        await using var again = new HomePortFactory { DataFolder = _factory.DataPath };
        using var client = again.CreateClient();
        using var page = await client.GetAsync(new Uri("/signin", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Single(again.Logs.Entries.Select(entry => entry.Message), message => message.Contains("'tabs.dock' can't be read", StringComparison.Ordinal));
        await using var scope = again.Services.CreateAsyncScope();
        Assert.Equal(shape == "fields" ? Fields(typeof(DockApps)) : shape, await StoredAsync(scope.ServiceProvider));
        Assert.NotNull(user);

        static string Fields(Type type) =>
            new JsonObject(type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.SetMethod?.IsPublic == true && p.GetCustomAttribute<JsonIgnoreAttribute>() is null && p.GetCustomAttribute<JsonExtensionDataAttribute>() is null)
                .Select(p => KeyValuePair.Create(JsonNamingPolicy.CamelCase.ConvertName(p.Name), JsonNode.Parse("[[[]]]")))) { ["x"] = 1 }.ToJsonString();
    }

    [Fact]
    public async Task Nothing_is_docked_and_nothing_is_lost_until_an_admin_repairs_it()
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        await SeedAsync();

        await InScopeAsync(async services =>
        {
            var (db, settings) = (services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>());
            Assert.Empty((await DockApps.LoadAsync(settings, Ct)).Apps);
            await DockGate.RecordRoutesAsync(db, settings, ["one.example.com"], Ct);
            await DockApps.ForgetAsync(db, settings, 1, Ct);
            Assert.Equal(DockApps.CantBeRead, (await DockConnect.UndockAsync(services, admin, 1, Ct))?.Message);
            return true;
        });
        Assert.Equal(Broken, await InScopeAsync(StoredAsync));
    }

    /// <summary>An Admin gets everywhere, and reads what's wrong where it can be repaired.</summary>
    [Fact]
    public async Task The_portal_and_the_admin_pages_open_and_the_Tabs_page_says_it()
    {
        await SeedAsync();
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("reader", GroupLevels.Admin));
        foreach (var path in new[] { "/", "/admin", "/admin/tabs" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal((path, HttpStatusCode.OK), (path, response.StatusCode));
            if (path == "/admin/tabs")
            {
                Assert.Contains("hp-unreadable-tabs-dock", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>The app may be docked through the gate, so it stays there, and never lets in more people than see the tab.</summary>
    [Fact]
    public async Task A_tabs_app_on_the_gate_stays_and_follows_who_sees_the_tab()
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        await SeedAsync();
        await InScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            var tab = new Tab { Name = "Gated", Url = "https://three.example.com/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            db.GatedApps.Add(new GatedApp { Host = "three.example.com", BackendUrl = "http://192.0.2.3/", TabId = tab.Id, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);

            tab.GroupId = GroupLevels.Admin;
            var (_, error) = await AppAddresses.SyncAsync(db, services, admin, TimeProvider.System, tab, new AppAddressRequest(), Confirmed.Done);
            Assert.Null(error);
            Assert.Equal((GroupLevels.Admin, "three.example.com"), (db.GatedApps.Single().MinGroupId, db.GatedApps.Single().Host));
            return true;
        });
    }

    /// <summary>Only an app whose own entry is whole comes back as it was; one from the gate has to be docked again.</summary>
    [Fact]
    public async Task A_repair_brings_back_the_apps_that_can_still_be_read()
    {
        var (admin, coAdmin) = (await CallerAsync(GroupLevels.Admin), await CallerAsync(GroupLevels.CoAdmin));
        await SeedAsync();

        Assert.Equal(403, (await RepairAsync(coAdmin))?.Status);
        Assert.Equal(Broken, await InScopeAsync(StoredAsync));
        Assert.Null(await RepairAsync(admin));

        var apps = await InScopeAsync(services => DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), Ct));
        Assert.False(apps.Damaged);
        Assert.Equal([1, 3], apps.Apps.Keys.Order());
        Assert.Equal(("https://one.example.com", "theme", false), (apps.Apps[1].Origin, apps.Apps[1].Grants, apps.Apps[1].GatedChanged));
        Assert.True(apps.Apps[3] is { Gated: true, GatedChanged: true, GatedPaused: true });
        Assert.True(apps.Other!.ContainsKey("newer"));
        Assert.True(await InScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(entry => entry.Action == SettingsRepair.Action, Ct)));
    }

    [Fact]
    public async Task Frame_hints_that_cant_be_read_start_again()
    {
        await StoreAsync(TabFrameHints.Section, """{"blocked":{"1":null}}""");
        var portal = new Uri("https://home.example.com");
        await InScopeAsync(async services =>
        {
            var (db, settings) = (services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>());
            var tab = new Tab { Name = "App", Url = "https://app.example.com/", Type = TabType.Iframe, CategoryId = (await db.Categories.FirstOrDefaultAsync(Ct))?.CategoryId ?? 0 };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            Assert.False((await TabFrameHints.LoadAsync(settings, Ct)).IsBlocked(tab, portal));
            await TabFrameHints.RecordAsync(db, settings, tab.Id, tab.Url, portal, FrameVerdict.Blocked, Ct);
            Assert.True((await TabFrameHints.LoadAsync(settings, Ct)).IsBlocked(tab, portal));
            return true;
        });
    }

    private Task<AdminError?> RepairAsync(CurrentUser caller) => InScopeAsync(services =>
        AdminWrite.RunAsync(services.GetRequiredService<HomePortDb>(), () => SettingsRepair.SetUpAgainAsync<DockApps>(
            AdminCall.ForPage(services, caller) with { Confirmation = Confirmed.Passed }, DockApps.Section, ConfirmGroup.Apps, Ct), Ct));

    private async Task<CurrentUser> CallerAsync(int group)
    {
        var user = await _factory.AddUserAsync("dock-" + group, group);
        using var client = await _factory.SignedInClientAsync(user);
        string? session = null;
        await _factory.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return new CurrentUser(user.Id, user.Username, group, session);
    }

    private Task SeedAsync() => StoreAsync(DockApps.Section, Broken);

    private Task StoreAsync(string section, string json) => _factory.UpdateAsync(async db =>
    {
        db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
    });

    private static Task<string> StoredAsync(IServiceProvider services) =>
        services.GetRequiredService<HomePortDb>().Settings.AsNoTracking().Where(s => s.Name == DockApps.Section).Select(s => s.Json).SingleAsync(Ct);

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }
}
