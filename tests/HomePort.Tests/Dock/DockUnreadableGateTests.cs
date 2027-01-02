using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Dock;

/// <summary>Docked apps that can't be read: which ones count, and what was docked through the gate stays there until it's paired again.</summary>
public sealed class DockUnreadableGateTests : IDisposable
{
    private const int TabId = 1;

    private readonly HomePortFactory _factory = new() { Settings = [("HomePort:PublicUrl", "https://home.example.com")] };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    /// <summary>As for reading them: an earlier one of that name was never in use, so its pairing doesn't come back.</summary>
    [Theory]
    [InlineData("""{"2":7}""")]
    [InlineData("7")]
    [InlineData("null")]
    public async Task Of_two_lists_of_apps_only_the_last_one_counts(string last)
    {
        var admin = await SeedAsync($$"""{"apps":{"1":{{Entry()}}},"Apps":{{last}}}""", gate: false);
        Assert.Null(await RepairAsync(admin));
        Assert.Empty((await AppsAsync()).Apps);
    }

    /// <summary>Half a character in one name costs that name, not every app.</summary>
    [Theory]
    [InlineData("""{"\ud800":1,"apps":{"1":ENTRY}}""")]
    [InlineData("""{"apps":{"\ud800":{},"1":ENTRY}}""")]
    [InlineData("""{"apps":{"2":{"\ud800":1},"1":ENTRY}}""")]
    public async Task Half_a_character_in_a_name_leaves_the_other_apps(string stored)
    {
        var admin = await SeedAsync(stored.Replace("ENTRY", Entry(), StringComparison.Ordinal), gate: false);
        Assert.Null(await RepairAsync(admin));
        Assert.Equal("theme", Assert.Single((await AppsAsync()).Apps).Value.Grants);
    }

    /// <summary>
    /// Whatever is left of an app that was docked through the gate: nothing is granted, it isn't shown in a frame, and no save, no
    /// button and no undocking takes its app off the gate.
    /// </summary>
    [Theory]
    [InlineData("""{"apps":{"1":{"origin":"https://one.example.com","grants":7,"gated":true}}}""")]
    [InlineData("""{"apps":{"1":WHOLE,"2":7}}""")]
    [InlineData("""{"apps":{"1":OTHER,"2":7}}""")]
    [InlineData("""{"apps":{"1":OTHER}}""")]
    [InlineData("""{"apps":{"1":GATED,"01":ENTRY}}""")]
    [InlineData("""{"apps":{"1":GATED},"Apps":{"2":ENTRY}}""")]
    [InlineData("""{"apps":{"1":{"\ud800":1}}}""")]
    [InlineData("""{"apps":{"1":{"origin":"https://one.example.com","grants":7,"gated":"?"}}}""")]
    [InlineData("""{"apps":{"1":{"origin":"https://one.example.com","grants":7,"gated":false}}}""")]
    [InlineData("""{"apps":{"1":null}}""")]
    [InlineData("""{"apps":{"2":7}}""")]
    [InlineData("""{"apps":{"1":ENTRY,"2":7}}""")]
    [InlineData("""{"apps":7}""")]
    [InlineData("{")]
    public async Task What_came_through_the_gate_stays_there_and_paused_until_its_paired(string stored)
    {
        var admin = await SeedAsync(stored.Replace("ENTRY", Entry(), StringComparison.Ordinal).Replace("OTHER", Entry("other"), StringComparison.Ordinal)
            .Replace("WHOLE", WholeGated(), StringComparison.Ordinal)
            .Replace("GATED", Entry()[..^1] + ",\"gated\":true}", StringComparison.Ordinal));
        var gate = await GateAsync();
        await PausedAsync();

        Assert.Null((await SaveAsync(admin, tab => tab.Name = "One")).Error);
        var damaged = (await AppsAsync()).Damaged;
        if (damaged)
        {
            Assert.Null(await RepairAsync(admin));
        }

        await PausedAsync();
        Assert.Null(await InScopeAsync(services => DockConnect.LeaveUnpairedAsync(Confirmed.Call(services, admin), [TabId], Ct)));
        await PausedAsync();
        Assert.Null((await SaveAsync(admin, tab => tab.GroupId = GroupLevels.Admin)).Error);
        if (damaged)
        {
            Assert.Equal(409, (await SaveAsync(admin, tab => tab.Type = TabType.NewWindow)).Error?.Status);
        }

        Assert.Equal(gate! with { Group = GroupLevels.Admin }, await GateAsync());

        // An Admin undocks that one tab: then it's an ordinary one.
        Assert.Null(await InScopeAsync(services => DockConnect.UndockAsync(services, admin, TabId, Ct)));
        Assert.Null((await SaveAsync(admin, tab => tab.Type = TabType.Iframe)).Error);
        Assert.Null(await GateAsync());
    }

    /// <summary>One whose rights nobody can be sure of is docked again by an Admin: there twice, or an older part missing next to a newer one.</summary>
    [Theory]
    [InlineData("""{"apps":{"1":ENTRY,"1":ENTRY}}""")]
    [InlineData("""{"apps":{"1":ENTRY,"01":ENTRY}}""")]
    [InlineData("""{"apps":{"1":ENTRY},"apps":{"1":ENTRY}}""")]
    [InlineData("""{"apps":{"1":ENTRY,"2":ENTRY,"3":7}}""")]
    [InlineData("""{"apps":{"1":{"grants":"theme navigate",PARTS}}""")]
    [InlineData("""{"apps":{"1":{"gatedChanged":false,PARTS}}""")]
    [InlineData("""{"apps":{"1":{"shownLinks":"admin.user",PARTS}}""")]
    [InlineData("""{"apps":{"1":ENTRY},"pairAgain":{"1":{"name":"One","gated":false}},"x":"\ud800","pairAgainUnsure":7}""")]
    public async Task An_app_nobody_can_be_sure_of_doesnt_come_back(string stored)
    {
        var admin = await SeedAsync(stored.Replace("ENTRY", Entry(), StringComparison.Ordinal).Replace("PARTS", Entry()[1..], StringComparison.Ordinal), gate: false);
        Assert.True((await AppsAsync()).Damaged);
        Assert.Null(await RepairAsync(admin));
        Assert.Empty((await AppsAsync()).Apps);
        Assert.Contains(TabId, (await AppsAsync()).PairAgain.Keys);
    }

    /// <summary>What HomePort saves is whole, as every release saved it.</summary>
    [Fact]
    public void What_any_release_saved_is_whole()
    {
        Assert.Equal(typeof(DockApp).GetProperties().Select(property => property.Name).Order(), DockApps.Releases.SelectMany(release => release).Order());
        for (var releases = 1; releases <= DockApps.Releases.Length; releases++)
        {
            var app = JsonSerializer.SerializeToNode(JsonSerializer.Deserialize<DockApp>(Entry(), JsonSerializerOptions.Web), JsonSerializerOptions.Web)!.AsObject();
            foreach (var later in DockApps.Releases.Skip(releases).SelectMany(release => release))
            {
                Assert.True(app.Remove(JsonNamingPolicy.CamelCase.ConvertName(later)));
            }

            Assert.False(SettingsStore.IsDamaged("{\"apps\":{\"1\":" + app.ToJsonString() + "}}", typeof(DockApps)), $"release {releases}");
        }
    }

    /// <summary>Only those the page showed, and nothing when they can't be read by then.</summary>
    [Fact]
    public async Task Leaving_them_takes_those_the_page_showed()
    {
        var admin = await SeedAsync("""{"apps":{"1":null,"2":null}}""", gate: false);
        await SecondTabAsync();
        Assert.Null(await RepairAsync(admin));
        Assert.Null(await LeaveAsync(admin, 2, 7));
        Assert.Equal([1], (await AppsAsync()).PairAgain.Keys);
        await _factory.UpdateAsync(db => db.Settings.Where(s => s.Name == DockApps.Section).ExecuteUpdateAsync(set => set.SetProperty(s => s.Json, "{"), Ct));
        Assert.Equal((409, DockApps.CantBeRead), await LeaveAsync(admin, 1) is { } error ? (error.Status, error.Message) : default);
    }

    /// <summary>It asks who it is first, and the audit log names the tabs.</summary>
    [Fact]
    public async Task Leaving_the_rest_as_ordinary_tabs_is_confirmed_and_audited()
    {
        var admin = await SeedAsync("""{"apps":{"1":null}}""", gate: false);
        Assert.Null(await RepairAsync(admin));
        Assert.NotNull((await InScopeAsync(services => DockConnect.LeaveUnpairedAsync(AdminCall.ForPage(services, admin), [TabId], Ct)))?.Ask);
        Assert.Single((await AppsAsync()).PairAgain);

        Assert.Null(await LeaveAsync(admin, 1));
        Assert.Empty((await AppsAsync()).PairAgain);
        Assert.Equal("Left as ordinary tabs: 1", await InScopeAsync(services =>
            services.GetRequiredService<HomePortDb>().AuditLog.Where(entry => entry.Action == "tab.dock.remove").Select(entry => entry.Detail).SingleAsync(Ct)));
    }

    /// <summary>
    /// Who has to pair again is between HomePort and its Admins. A docked app gets what its pane says (dock-host.js makes
    /// <c>dock:hello</c> of that) and what HomePort's Dock routes answer, and neither knows of it.
    /// </summary>
    [Fact]
    public async Task No_docked_app_hears_who_has_to_pair_again()
    {
        var admin = await SeedAsync("""{"apps":{"1":ENTRY,"2":{"origin":"https://two.example.com","grants":7,"manifest":"{\"name\":\"Hidden app\"}"}}}""".Replace("ENTRY", Entry(), StringComparison.Ordinal), gate: false);
        await SecondTabAsync();
        Assert.Null(await RepairAsync(admin));
        Assert.Equal("Hidden app", (await AppsAsync()).PairAgain[2].Name);

        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("visitor", GroupLevels.Admin));
        var page = await client.GetStringAsync(new Uri("/tab/One", UriKind.Relative), Ct);
        Assert.Contains("data-dock-origin=\"https://one.example.com\"", page, StringComparison.Ordinal);
        foreach (var path in new[] { "/tab/One", "/tab/Second", "/api/dock/badges", "/api/v1/tabs", "/api/v2/tabs", "/api/v1/settings/tabs.dock" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("Hidden app", text, StringComparison.Ordinal);
            Assert.DoesNotContain("pairAgain", text, StringComparison.OrdinalIgnoreCase);
        }

        // Nothing else reads it: a new reader is added here once it's sure that no app gets it.
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "HomePort.slnx")))
        {
            root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar))!;
        }

        var separator = Path.DirectorySeparatorChar;
        var readers = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file) is ".cs" or ".razor" or ".js" && !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            .Where(file => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(file), @"([dD]ocks|[aA]pps|left|DockApps)\.PairAgain|""pairAgain"))
            .Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal);
        Assert.Equal("DockApps.cs, DockConnect.cs, TabsPage.razor", string.Join(", ", readers));
    }

    /// <summary>An ordinary user can't pair anything, so the tab only says who can.</summary>
    [Fact]
    public async Task A_paused_tab_tells_an_ordinary_user_that_an_admin_has_to_do_it()
    {
        await SeedAsync("{");
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("viewer", GroupLevels.User));
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/tab/One", UriKind.Relative), Ct));
        Assert.Contains("An admin has to set this up again", page, StringComparison.Ordinal);
        Assert.DoesNotContain("on the Tabs page", page, StringComparison.Ordinal);
    }

    /// <summary>By the gate that's there, whatever the tab is changed to: until the repair only who sees it changes.</summary>
    [Theory]
    [InlineData(TabType.NewWindow, false)]
    [InlineData(TabType.NewWindow, true)]
    [InlineData(TabType.Internal, false)]
    public async Task No_other_way_of_opening_the_tab_changes_its_gate_before_the_repair(TabType type, bool sameWindow)
    {
        var admin = await SeedAsync("{");
        var gate = await GateAsync();
        await SaveAsync(admin, tab => (tab.Type, tab.SameWindow) = (type, sameWindow));
        Assert.Equal(gate, await GateAsync());
        await SaveAsync(admin, tab => (tab.Type, tab.SameWindow) = (type, sameWindow), new AppAddressRequest { Backend = "http://192.0.2.99/", OwnAddress = true, Bar = GateBarChoice.Pill });
        Assert.Equal(gate, await GateAsync());
    }

    /// <summary>Deleting the tab or its app is for after the repair, by the page, both APIs and the Gate page alike.</summary>
    [Fact]
    public async Task Neither_the_tab_nor_its_gate_is_deleted_before_the_repair()
    {
        var admin = await SeedAsync("{");
        var gate = await GateAsync();
        Assert.Equal(409, (await InScopeAsync(services => AdminWrite.RunAsync(services.GetRequiredService<HomePortDb>(), async () =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            return (await AppAddresses.RemoveForDeletedTabAsync(db, admin, TimeProvider.System, await db.Tabs.SingleAsync(tab => tab.Id == TabId, Ct))).Error;
        }, Ct)))?.Status);
        Assert.Equal(409, (await InScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            return await GateAdmin.DeleteAppAsync(db, admin, TimeProvider.System, (await db.GatedApps.SingleAsync(Ct)).Id);
        }))?.Status);

        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("deleter", GroupLevels.Admin));
        foreach (var path in new[] { "/api/v2/tabs/1", "/api/admin/v1/tabs/1" })
        {
            using var response = await client.DeleteAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.False(response.IsSuccessStatusCode, path);
        }

        Assert.Equal(gate, await GateAsync());
        Assert.True(await InScopeAsync(services => services.GetRequiredService<HomePortDb>().Tabs.AnyAsync(tab => tab.Id == TabId, Ct)));
    }

    /// <summary>The first version with docking allowed it, so an update doesn't undock either one.</summary>
    [Fact]
    public async Task Two_tabs_that_dock_one_app_stay_docked_and_the_page_says_so()
    {
        await SeedAsync("""{"apps":{"1":ENTRY,"2":ENTRY}}""".Replace("ENTRY", Entry(), StringComparison.Ordinal), gate: false);
        await SecondTabAsync();
        await _factory.UpdateAsync(async db =>
        {
            (await db.Tabs.SingleAsync(tab => tab.Id == 2, Ct)).Url = "https://one.example.com/second";
            await db.SaveChangesAsync(Ct);
        });
        Assert.Equal([1, 2], (await AppsAsync()).Apps.Keys.Order());
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("looks", GroupLevels.Admin));
        Assert.Contains("The tabs One and Second dock the same app, https://one.example.com.", WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct)), StringComparison.Ordinal);

        // One that only kept its entry while it opens elsewhere isn't docked.
        await _factory.UpdateAsync(async db =>
        {
            (await db.Tabs.SingleAsync(tab => tab.Id == 2, Ct)).Url = "https://two.example.com/";
            await db.SaveChangesAsync(Ct);
        });
        Assert.DoesNotContain("dock the same app", await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    private Task<AdminError?> LeaveAsync(CurrentUser admin, params int[] shown) =>
        InScopeAsync(services => DockConnect.LeaveUnpairedAsync(Confirmed.Call(services, admin), shown, Ct));

    private Task SecondTabAsync() => _factory.UpdateAsync(async db =>
    {
        db.Tabs.Add(new Tab { Id = 2, Name = "Second", Url = "https://two.example.com/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User });
        await db.SaveChangesAsync(Ct);
    });

    private async Task PausedAsync()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("visitor-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin));
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/tab/One", UriKind.Relative), Ct));
        Assert.Contains("One is paused here", page, StringComparison.Ordinal);
        Assert.DoesNotContain(" src=\"https://one.example.com", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dock-origin", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dock-grants", page, StringComparison.Ordinal);
    }

    private sealed record Gate(int Id, string Host, string Backend, int Group, string Headers, bool Bar);

    private Task<Gate?> GateAsync() => InScopeAsync(async services =>
        await services.GetRequiredService<HomePortDb>().GatedApps.AsNoTracking().SingleOrDefaultAsync(app => app.TabId == TabId, Ct) is { } app
            ? new Gate(app.Id, app.Host, app.BackendUrl, app.MinGroupId, JsonSerializer.Serialize(app.HeaderRules), app.InjectBar) : null);

    // As the tab editor's save does it.
    private Task<(AppAddressOutcome? Outcome, AdminError? Error)> SaveAsync(CurrentUser admin, Action<Tab> change, AppAddressRequest? request = null) => InScopeAsync(async services =>
    {
        var db = services.GetRequiredService<HomePortDb>();
        (AppAddressOutcome?, AdminError?) result = default;
        await AdminWrite.RunAsync(db, async () =>
        {
            var tab = await db.Tabs.SingleAsync(t => t.Id == TabId, Ct);
            change(tab);
            await db.SaveChangesAsync(Ct);
            result = await AppAddresses.SyncAsync(db, services, admin, TimeProvider.System, tab, request ?? new AppAddressRequest(), Confirmed.Done);
            return result.Item2;
        }, Ct);
        return result;
    });

    private async Task<CurrentUser> SeedAsync(string stored, bool gate = true)
    {
        await _factory.UpdateAsync(async db =>
        {
            await db.Tabs.ExecuteDeleteAsync(Ct);
            db.Tabs.Add(new Tab { Id = TabId, Name = "One", Url = "https://one.example.com/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User });
            db.Settings.Add(new SettingsSection { Name = DockApps.Section, Json = stored, Updated = DateTime.UtcNow });
            if (gate)
            {
                db.GatedApps.Add(new GatedApp
                {
                    Host = "one.example.com", BackendUrl = "http://192.0.2.3/", TabId = TabId, MinGroupId = GroupLevels.User, InjectBar = false,
                    HeaderRules = [new GateHeaderRule { Name = "X-Key", Value = "kept" }],
                });
            }

            await db.SaveChangesAsync(Ct);
        });
        var user = await _factory.AddUserAsync("dock-gate-admin", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(user);
        string? session = null;
        await _factory.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session);
    }

    // As HomePort saves it.
    private static string WholeGated()
    {
        var app = JsonSerializer.Deserialize<DockApp>(Entry(), JsonSerializerOptions.Web)!;
        app.Gated = true;
        return JsonSerializer.Serialize(app, JsonSerializerOptions.Web);
    }

    private static string Entry(string host = "one")
    {
        var manifest = JsonNode.Parse(FakeDockApp.DefaultManifest)!;
        manifest["name"] = "One";
        return $$"""{"origin":"https://{{host}}.example.com","grants":"theme","manifest":{{JsonSerializer.Serialize(manifest.ToJsonString())}}}""";
    }

    private Task<DockApps> AppsAsync() => InScopeAsync(services => DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), Ct));

    private Task<AdminError?> RepairAsync(CurrentUser caller) => InScopeAsync(services =>
        AdminWrite.RunAsync(services.GetRequiredService<HomePortDb>(), () => SettingsRepair.SetUpAgainAsync<DockApps>(
            AdminCall.ForPage(services, caller) with { Confirmation = Confirmed.Passed }, DockApps.Section, ConfirmGroup.Apps, Ct), Ct));

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }
}
