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
    // One comes back; two's rights, three's gate and four's everything can't be known. Five was no app HomePort can show.
    private static readonly string Broken = $$"""
        {"apps":{"1":{"origin":"https://one.example.com","grants":"theme","manifest":{{Manifest("One")}},{{FirstRelease}}},
        "2":{"origin":"https://two.example.com","grants":7,"surfaces":"admin.user","manifest":{{Manifest("Two")}}},
        "3":{{JsonSerializer.Serialize(new DockApp { Origin = "https://three.example.com", Gated = true, Manifest = JsonSerializer.Deserialize<string>(Manifest("Three"))! }, JsonSerializerOptions.Web)}},
        "4":null,"5":{"origin":"https://five.example.com","grants":"theme","manifest":"{}",{{FirstRelease}}} },"newer":1}
        """;

    /// <summary>What the first version with docking wrote next to an app's address, grants and manifest, also when there was nothing to say.</summary>
    internal const string FirstRelease = """
        "permissions":"","sandbox":"","manifestBase":null,"manifestFetched":"2026-12-22T10:00:00Z","paired":"2026-12-22T10:00:00Z","pairedBy":"admin","manual":false,"weakerIsolationAccepted":false,"lastCheck":null,"lastCheckAllowed":true
        """;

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

    /// <summary>A right that's gone, or isn't one, is none: the app isn't docked until an Admin docks it again.</summary>
    [Theory]
    [InlineData("grants", "7")]
    [InlineData("grants", "null")]
    [InlineData("grants", "[\"theme\"]")]
    [InlineData("surfaces", "{}")]
    [InlineData("permissions", "false")]
    [InlineData("sandbox", "7")]
    [InlineData("heldLinks", "7")]
    [InlineData("shownLinks", "null")]
    [InlineData("heldLinks", "null")]
    [InlineData("gated", "\"no\"")]
    public async Task Rights_that_cant_be_read_arent_granted(string field, string value)
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        await TabsAsync("One");
        var stored = JsonSerializer.SerializeToNode(new DockApp
        {
            Origin = "https://one.example.com", Manifest = JsonSerializer.Deserialize<string>(Manifest("One"))!,
            Grants = "theme navigate surfaces", Surfaces = "admin.user", Permissions = "camera", Sandbox = "allow-downloads",
        }, JsonSerializerOptions.Web)!;
        Assert.False(SettingsStore.IsDamaged("{\"apps\":{\"1\":" + stored.ToJsonString() + "}}", typeof(DockApps)));
        stored[field] = JsonNode.Parse(value);
        await StoreAsync(DockApps.Section, "{\"apps\":{\"1\":" + stored.ToJsonString() + "}}");

        Assert.Empty((await AppsAsync()).Apps);
        Assert.Null(await RepairAsync(admin));
        var apps = await AppsAsync();
        Assert.Empty(apps.Apps);
        Assert.Equal("One", apps.PairAgain[1].Name);
    }

    /// <summary>By the app's name, or the tab's and its address, before the repair and after it until an Admin paired them or leaves them.</summary>
    [Fact]
    public async Task The_page_names_who_has_to_pair_again()
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        await TabsAsync("One", "Second", "Three", "Four");
        await SeedAsync();
        string[] names = ["Two (the tab Second)", "Three, paused and kept on the gate", "the tab Four (https://four.example.com/)"];

        var page = await PageAsync("/admin/tabs");
        Assert.Contains("brings back One with", page, StringComparison.Ordinal);
        Assert.Contains("These have to pair with HomePort again:", page, StringComparison.Ordinal);
        Assert.Equal(names, Waiting(page));

        Assert.Null(await RepairAsync(admin));
        page = await PageAsync("/admin/tabs");
        Assert.DoesNotContain("hp-unreadable-tabs-dock", page, StringComparison.Ordinal);
        Assert.Contains("These have to pair with HomePort again:", page, StringComparison.Ordinal);
        names[1] += " Pair again Undock";
        Assert.Equal(names, Waiting(page));

        // One that's undocked, or whose tab goes, isn't named any more.
        Assert.Null(await InScopeAsync(services => DockConnect.UndockAsync(services, admin, 2, Ct)));
        await InScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            await db.Tabs.Where(tab => tab.Id == 4).ExecuteDeleteAsync(Ct);
            await DockApps.ForgetAsync(db, services.GetRequiredService<SettingsStore>(), 4, Ct);
            return true;
        });
        Assert.Equal([3], (await AppsAsync()).PairAgain.Keys);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        Assert.Equal(403, (await InScopeAsync(services => DockConnect.LeaveUnpairedAsync(Confirmed.Call(services, coAdmin), [3], Ct)))?.Status);
        // Three came through the gate, so it isn't the button's to leave.
        Assert.Null(await InScopeAsync(services => DockConnect.LeaveUnpairedAsync(Confirmed.Call(services, admin), [1, 3], Ct)));
        Assert.Equal([1, 3], (await AppsAsync()).Apps.Keys.Order());
        page = await PageAsync("/admin/tabs");
        Assert.Equal(["Three, paused and kept on the gate Pair again Undock"], Waiting(page));
        Assert.DoesNotContain("Leave the rest", page, StringComparison.Ordinal);
        // One is docked, and the one that waits isn't said to be.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, ">Docked<"));
    }

    /// <summary>Nobody can tell then, so it says that instead of naming an app.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("""{"newer":1}""")]
    [InlineData("""{"apps":{"one":{}}}""")]
    public async Task When_nothing_says_which_tabs_were_docked_the_page_says_that(string stored)
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        await TabsAsync("One", "Second");
        await StoreAsync(DockApps.Section, stored);
        const string Words = "HomePort can't read which of these tabs were docked. The ones that were have to pair with HomePort again:";
        string[] tabs = ["the tab One (https://one.example.com/)", "the tab Second (https://second.example.com/)"];

        var page = await PageAsync("/admin/tabs");
        Assert.Contains(Words, page, StringComparison.Ordinal);
        Assert.Equal(tabs, Waiting(page));
        Assert.Null(await RepairAsync(admin));
        page = await PageAsync("/admin/tabs");
        Assert.Contains(Words, page, StringComparison.Ordinal);
        Assert.Equal(tabs, Waiting(page));
    }

    /// <summary>The tab opens as an ordinary one with nothing of Dock's, and links to the app's pages and the front door go on finding it.</summary>
    [Theory]
    [InlineData(PortalMode.Full, false)]
    [InlineData(PortalMode.Full, true)]
    [InlineData(PortalMode.FrontDoor, false)]
    [InlineData(PortalMode.FrontDoor, true)]
    public async Task Tabs_and_links_go_on_working(string mode, bool repaired)
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        await TabsAsync("One", "Second", "Three", "Four", "Five", "Never");
        await SeedAsync();
        await _factory.UpdateAsync(db => PortalMode.SaveAsync(new SettingsStore(db, TimeProvider.System), mode, Ct));
        if (repaired)
        {
            Assert.Null(await RepairAsync(admin));
        }

        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("visitor", GroupLevels.User));
        foreach (var name in new[] { "One", "Second", "Four", "Five" })
        {
            var host = $"https://{name.ToLowerInvariant()}.example.com";
            var page = await client.GetStringAsync(new Uri($"/tab/{name}?at=/people?id=7", UriKind.Relative), Ct);
            Assert.Contains($"src=\"{host}/people?id=7\"", page, StringComparison.Ordinal);
            Assert.Equal(repaired && name == "One", page.Contains($"data-dock-origin=\"{host}\"", StringComparison.Ordinal));
            // A docked tab's frame with nothing allowed, never an ordinary tab's wider one.
            Assert.Contains($"sandbox=\"{DockGrants.BaseSandbox}\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain("evil.example", await client.GetStringAsync(new Uri($"/tab/{name}?at=//evil.example/", UriKind.Relative), Ct), StringComparison.Ordinal);
        }

        // A tab that never was docked is as it is without any of this.
        using var never = await client.GetAsync(new Uri("/tab/Never?at=/people", UriKind.Relative), Ct);
        Assert.Equal(mode == PortalMode.FrontDoor ? HttpStatusCode.NotFound : HttpStatusCode.OK, never.StatusCode);
        Assert.DoesNotContain("never.example.com/people", await never.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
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

    private Task<DockApps> AppsAsync() => InScopeAsync(services => DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), Ct));

    // Tabs 1, 2, 3 and so on, each at its name's address.
    private Task TabsAsync(params string[] names) => _factory.UpdateAsync(async db =>
    {
        await db.Tabs.ExecuteDeleteAsync(Ct);
        db.Tabs.AddRange(names.Select((name, index) => new Tab
        {
            Id = index + 1, Name = name, Url = $"https://{name.ToLowerInvariant()}.example.com/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User, Order = index,
        }));
        await db.SaveChangesAsync(Ct);
    });

    // Quoted, as it's stored.
    private static string Manifest(string name)
    {
        var manifest = JsonNode.Parse(FakeDockApp.DefaultManifest)!;
        manifest["name"] = name;
        return JsonSerializer.Serialize(manifest.ToJsonString());
    }

    private async Task<string> PageAsync(string path)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("reader-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin));
        return WebUtility.HtmlDecode(await client.GetStringAsync(new Uri(path, UriKind.Relative), Ct));
    }

    // The list of those that have to pair again, as it reads.
    private static List<string> Waiting(string page)
    {
        var start = page.IndexOf("<ul", page.IndexOf("have to pair with HomePort again:", StringComparison.Ordinal), StringComparison.Ordinal);
        return [.. System.Text.RegularExpressions.Regex.Matches(page[start..page.IndexOf("</ul>", start, StringComparison.Ordinal)], "<li.*?</li>", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(item => string.Join(' ', System.Text.RegularExpressions.Regex.Replace(item.Value, "<svg.*?</svg>|<[^>]*>", " ", System.Text.RegularExpressions.RegexOptions.Singleline).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace(" ,", ",", StringComparison.Ordinal))];
    }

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
