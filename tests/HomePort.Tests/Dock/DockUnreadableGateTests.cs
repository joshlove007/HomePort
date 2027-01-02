using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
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

    private readonly HomePortFactory _factory = new() { Settings = [("HomePort:PublicUrl", "https://home.example.com"), ("HomePort:AdditionalHosts:0", "other-name.example.com")] };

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
    [InlineData("""{"apps":{"1":MOVED}}""")]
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
            .Replace("WHOLE", WholeGated(), StringComparison.Ordinal).Replace("MOVED", WholeGated("other"), StringComparison.Ordinal)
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
    [InlineData("""{"apps":{"1":ENTRY},"pairAgain":{"1":{"name":"One","gated":false}}}""")]
    [InlineData("""{"apps":{"1":ENTRY},"pairAgain":{"1":{"name":"One","gated":true}}}""")]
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

            // Granted nothing at all, little, and much.
            foreach (var (grants, more, by) in new[] { ("", "", null), ("theme", "", "admin"), ("theme navigate sections search badge", "camera microphone fullscreen", "admin") })
            {
                (app["grants"], app["permissions"], app["sandbox"], app["pairedBy"], app["manifestBase"], app["lastCheck"]) = (grants, more, more.Length > 0 ? "allow-downloads" : "", by, null, null);
                Assert.False(SettingsStore.IsDamaged(Stored(app), typeof(DockApps)), $"release {releases}");
            }

            // Every release wrote all of its own and all older ones, empty ones too.
            foreach (var field in DockApps.Releases.Take(releases).SelectMany(release => release).Select(JsonNamingPolicy.CamelCase.ConvertName).Where(_ => releases is 1 or 2))
            {
                if (releases == 2 && field == "surfaces")
                {
                    continue;
                }

                var less = app.DeepClone().AsObject();
                less.Remove(field);
                Assert.True(SettingsStore.IsDamaged(Stored(less), typeof(DockApps)), $"release {releases} without {field}");
            }
        }

        static string Stored(JsonObject app) => "{\"apps\":{\"1\":" + app.ToJsonString() + "}}";
    }

    /// <summary>The one a repair makes: it came through the gate, doesn't count, and has to pair again. Any other overlap is damage.</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task A_docked_app_only_waits_too_when_it_came_through_the_gate(bool changed, bool gated, bool damaged)
    {
        var app = JsonSerializer.Deserialize<DockApp>(WholeGated(), JsonSerializerOptions.Web)!;
        app.GatedChanged = changed;
        await SeedAsync(JsonSerializer.Serialize(new { apps = new Dictionary<int, DockApp> { [1] = app }, pairAgain = new Dictionary<int, DockPairAgain> { [1] = new() { Name = "One", Gated = gated } } }, JsonSerializerOptions.Web));
        Assert.Equal(damaged, (await AppsAsync()).Damaged);
        Assert.NotEqual(DockState.Docked, await StateAsync());
    }

    /// <summary>What's saved afterwards can always be read: the mark goes in the same write as the pairing, and stays with everything else.</summary>
    [Theory]
    [InlineData("pair")]
    [InlineData("check")]
    [InlineData("leave")]
    [InlineData("gate")]
    public async Task Nothing_saved_after_a_repair_is_damage(string next)
    {
        var admin = await SeedAsync("""{"apps":{"1":""" + WholeGated() + ""","2":7}}""");
        Assert.Null(await RepairAsync(admin));
        Assert.True((await AppsAsync()) is { Damaged: false } repaired && repaired.Apps.ContainsKey(TabId) && repaired.PairAgain.ContainsKey(TabId));
        if (next == "leave")
        {
            await LeaveAsync(admin, TabId, 2);
        }
        else
        {
            await InScopeAsync(async services =>
            {
                var (db, store) = (services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>());
                if (next == "gate")
                {
                    await DockGate.RecordRoutesAsync(db, store, ["one.example.com"], Ct);
                    return true;
                }

                await DockApps.UpdateAsync(db, store, apps =>
                {
                    // As DockConnect saves a new pairing and "Check again".
                    _ = next == "pair" ? apps.Apps[TabId] = new DockApp { Origin = apps.Apps[TabId].Origin, Gated = true, Manifest = apps.Apps[TabId].Manifest } : null;
                    (apps.Apps[TabId].LastCheck, apps.Apps[TabId].GatedPaused) = (DateTime.UtcNow, false);
                    return Task.FromResult(true);
                }, Ct);
                return true;
            });
        }

        var saved = await AppsAsync();
        Assert.False(saved.Damaged);
        Assert.Equal(next != "pair", saved.PairAgain.ContainsKey(TabId));
        Assert.Equal(next == "pair" ? DockState.Docked : DockState.WaitsOnGate, await StateAsync());
    }

    /// <summary>Alone or with other sections in one query, damaged settings give the same answer, and the log says it once for what's stored.</summary>
    [Fact]
    public async Task Both_ways_of_reading_give_the_same_answer()
    {
        await SeedAsync("{");
        var lines = new Lines();
        string[] shapes =
        [
            "{", "null", "7", "{}", """{"apps":5}""", """{"apps":{"1":7}}""", """{"apps":{"1":GATED,"2":7}}""", """{"apps":{"1":ENTRY,"1":ENTRY}}""", """{"apps":{"1":{"\ud800":1}}}""",
            """{"apps":{"1":ENTRY},"pairAgain":{"1":{"name":"One","gated":false}}}""", """{"apps":{"1":{"origin":"https://one.example.com"}}}""", """{"apps":{"1":ENTRY}}""",
        ];
        foreach (var stored in shapes.Select(shape => shape.Replace("GATED", WholeGated(), StringComparison.Ordinal).Replace("ENTRY", Entry(), StringComparison.Ordinal)))
        {
            await _factory.UpdateAsync(db => db.Settings.Where(s => s.Name == DockApps.Section).ExecuteUpdateAsync(s => s.SetProperty(x => x.Json, stored), Ct));
            lines.Count = 0;
            await InScopeAsync(async services =>
            {
                var store = new SettingsStore(services.GetRequiredService<HomePortDb>(), TimeProvider.System, lines);
                var alone = await store.GetAsync<DockApps>(DockApps.Section, Ct);
                var together = (await store.ReadTogetherAsync([DockApps.Section, "sso"], Ct)).Get<DockApps>(DockApps.Section);
                Assert.Equal((alone.Damaged, alone.TabsUnknown, JsonSerializer.Serialize(alone)), (together.Damaged, together.TabsUnknown, JsonSerializer.Serialize(together)));
                Assert.Equal(alone.Lost, together.Lost);
                Assert.Equal(alone.Damaged ? 1 : 0, lines.Count);
                return true;
            });
        }
    }

    private sealed class Lines : Microsoft.Extensions.Logging.ILogger<SettingsStore>
    {
        public int Count { get; set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Count++;
    }

    private Task<DockState> StateAsync() => InScopeAsync(async services =>
    {
        var db = services.GetRequiredService<HomePortDb>();
        return (await DockApps.LoadAsync(db, services.GetRequiredService<SettingsStore>(), Ct)).StateOf(await db.Tabs.AsNoTracking().SingleAsync(Ct));
    });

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

    /// <summary>
    /// An app somebody added on the Gate page serves the tab by its host. When nobody can tell which tabs were docked, or whether this one
    /// was through the gate, it's treated as if it was.
    /// </summary>
    [Theory]
    [InlineData("""{"apps":5}""")]
    [InlineData("{")]
    [InlineData("""{"apps":{"x":{}}}""")]
    [InlineData("""{"apps":{"2":7},"Apps":{}}""")]
    [InlineData("""{"apps":{"1":null}}""")]
    public async Task An_app_added_on_the_Gate_page_counts_as_the_tabs(string stored)
    {
        var admin = await SeedAsync(stored, byHand: true);
        await _factory.UpdateAsync(async db =>
        {
            (await db.Tabs.SingleAsync(Ct)).Url = "https://ONE.example.com:443/";
            await db.SaveChangesAsync(Ct);
        });
        await PausedAsync();
        Assert.Equal(409, (await DeleteGateAsync(admin))?.Status);

        Assert.Null(await RepairAsync(admin));
        await PausedAsync();
        Assert.Null(await LeaveAsync(admin, TabId));
        await PausedAsync();

        Assert.Null(await InScopeAsync(services => DockConnect.UndockAsync(services, admin, TabId, Ct)));
        Assert.Empty((await AppsAsync()).PairAgain);
        Assert.Null(await DeleteGateAsync(admin));
    }

    /// <summary>While the docked apps say whose they are, an ordinary tab in a frame behind the gate stays one.</summary>
    [Fact]
    public async Task An_ordinary_tab_behind_the_gate_isnt_paused_when_the_tabs_are_known()
    {
        var admin = await SeedAsync("""{"apps":{"2":7}}""", byHand: true);
        await SecondTabAsync();
        Assert.Null(await RepairAsync(admin));
        Assert.Equal([2], (await AppsAsync()).PairAgain.Keys);
    }

    [Theory]
    [InlineData(1, "elsewhere.example.com", null, "https://one.example.com/", true)]
    [InlineData(1, "home.example.com", "/one", "https://one.example.com/", true)]
    [InlineData(null, "one.example.com", null, "https://one.example.com/", true)]
    [InlineData(null, "one.example.com", null, " https://ONE.example.com:8443/page", true)]
    [InlineData(2, "one.example.com", null, "https://one.example.com/", true)]
    [InlineData(null, "one.example.com", "/one", "https://one.example.com/one", false)]
    [InlineData(null, "one.example.com", null, "http://192.0.2.3/", false)]
    [InlineData(null, "one.example.com", null, "https://one.example.com.evil.example/", false)]
    [InlineData(null, "one.example.com", null, "/speedtest", false)]
    [InlineData(null, "one.example.com", null, null, false)]
    public void Which_app_on_the_gate_serves_a_tab(int? tabId, string host, string? prefix, string? url, bool serves) =>
        Assert.Equal(serves, AppAddresses.Serves(
            new GatedApp { Host = host, PathPrefix = prefix, TabId = tabId, BackendUrl = "http://192.0.2.3/", Enabled = false }, new Tab { Id = 1, Name = "One", Url = url }));

    /// <summary>Docked without the gate, then in this window with an address of its own, then in a frame again: docked as it was.</summary>
    [Fact]
    public async Task A_tab_docked_without_the_gate_comes_back_from_this_window_as_it_was()
    {
        var admin = await SeedAsync("""{"apps":{"1":ENTRY}}""".Replace("ENTRY", Entry(), StringComparison.Ordinal));
        await _factory.UpdateAsync(async db =>
        {
            var tab = await db.Tabs.SingleAsync(Ct);
            (tab.Type, tab.SameWindow, tab.Url) = (TabType.NewWindow, true, "https://one.portal.example.com/");
            var app = await db.GatedApps.SingleAsync(Ct);
            (app.Host, app.BackendUrl) = ("one.portal.example.com", "https://one.example.com/");
            await db.SaveChangesAsync(Ct);
        });

        Assert.Null((await SaveAsync(admin, tab => (tab.Type, tab.SameWindow) = (TabType.Iframe, false))).Error);
        Assert.Null(await GateAsync());
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("back", GroupLevels.Admin));
        Assert.Contains("data-dock-origin=\"https://one.example.com\"", await client.GetStringAsync(new Uri("/tab/One", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    /// <summary>It opens another address than the one it was docked at through its app on the gate: the pages say so, and what to do.</summary>
    [Fact]
    public async Task A_gated_tab_that_moved_is_paused_and_says_why()
    {
        var admin = await SeedAsync("""{"apps":{"1":MOVED}}""".Replace("MOVED", WholeGated("other"), StringComparison.Ordinal));
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("moved", GroupLevels.Admin));
        Assert.Contains("opens another address now", WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/tab/One", UriKind.Relative), Ct)), StringComparison.Ordinal);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct));
        Assert.Contains("It was docked through its app on the gate and opens another address now.", page, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Pair again the tab One (https://one.example.com/)\"", page, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Undock the tab One (https://one.example.com/)\"", page, StringComparison.Ordinal);

        Assert.Null(await InScopeAsync(services => DockConnect.UndockAsync(services, admin, TabId, Ct)));
        Assert.DoesNotContain("another address now", await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    /// <summary>A whole entry for another address than the tab opens says nothing about the tab, so it doesn't stay behind a repair.</summary>
    [Fact]
    public async Task A_whole_entry_for_another_address_has_to_pair_again_too()
    {
        var admin = await SeedAsync("""{"apps":{"1":OTHER,"2":7}}""".Replace("OTHER", Entry("other"), StringComparison.Ordinal), gate: false);
        Assert.Null(await RepairAsync(admin));
        var apps = await AppsAsync();
        Assert.Empty(apps.Apps);
        Assert.False(apps.PairAgain[TabId].Gated);
    }

    /// <summary>Once the last of them is left or undocked, a later damage that does say which tabs is told as that.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Not_knowing_which_tabs_were_docked_ends_with_the_last_one(bool leave)
    {
        var admin = await SeedAsync("{", gate: false);
        Assert.Null(await RepairAsync(admin));
        Assert.True((await AppsAsync()).PairAgainUnsure);
        Assert.Null(leave ? await LeaveAsync(admin, TabId) : await InScopeAsync(services => DockConnect.UndockAsync(services, admin, TabId, Ct)));
        Assert.False((await AppsAsync()).PairAgainUnsure);
    }

    /// <summary>HomePort's own pages and address, or an address with variables, can't have been docked, so they don't wait for a pairing.</summary>
    [Theory]
    [InlineData("/speedtest")]
    [InlineData("https://home.example.com/speedtest")]
    [InlineData("https://HOME.example.com:8443/")]
    [InlineData("https://other-name.example.com/")]
    [InlineData("https://{username}.example.com/")]
    public async Task HomePorts_own_pages_dont_wait_for_a_pairing(string url)
    {
        var admin = await SeedAsync("""{"apps":5}""", gate: false);
        await SecondTabAsync();
        await _factory.UpdateAsync(async db =>
        {
            (await db.Tabs.SingleAsync(tab => tab.Id == 2, Ct)).Url = url;
            await db.SaveChangesAsync(Ct);
        });
        Assert.Null(await RepairAsync(admin));
        Assert.Equal([TabId], (await AppsAsync()).PairAgain.Keys);
    }

    /// <summary>A tab that waits doesn't keep HomePort's own address from being saved.</summary>
    [Fact]
    public async Task A_waiting_tab_at_HomePorts_address_doesnt_take_it()
    {
        await SeedAsync("""{"apps":{},"pairAgain":{"1":{"name":"One","gated":false}}}""", gate: false);
        foreach (var (url, free) in new[] { ("https://home.example.com/speedtest", true), ("https://new.example.com/", false) })
        {
            await _factory.UpdateAsync(async db =>
            {
                (await db.Tabs.SingleAsync(Ct)).Url = url;
                await db.SaveChangesAsync(Ct);
            });
            var check = await InScopeAsync(services => HomePort.Web.Address.AddressRules.CheckAsync(services, services.GetRequiredService<HomePortOptions>(),
                new HomePort.Web.Address.AddressValues { PublicUrl = free ? "https://home.example.com" : "https://new.example.com" }, null, null, Ct));
            Assert.Equal(free, !check.Errors.ContainsKey(HomePort.Web.Address.AddressRules.PublicUrlField));
        }
    }

    public static TheoryData<string, string, bool> States_and_changes()
    {
        var all = new TheoryData<string, string, bool>();
        foreach (var state in new[] { "docked", "moved", "waiting", "waiting on the gate", "one unknown", "all unknown" })
        {
            foreach (var change in new[] { "Internal", "new window", "this window", "address", "address and Internal", "off", "who sees it", "api Internal", "api new window", "v2 Internal", "delete", "import", "restore" })
            {
                all.Add(state, change, true);
                // HomePort's own app always makes a waiting tab one that waits on the gate.
                if (state != "waiting")
                {
                    all.Add(state, change, false);
                }
            }
        }

        return all;
    }

    /// <summary>
    /// The one rule: the app on the gate of a tab that was docked through it, or may have been, and that app's secrets only go with pairing
    /// again, undocking and deleting the tab. So whatever is changed in whatever state, through the page or an API, also when the tab is
    /// repaired, opens in a frame again and is changed once more.
    /// </summary>
    [Theory]
    [MemberData(nameof(States_and_changes))]
    public async Task A_tabs_app_stays_on_the_gate_whatever_changes(string state, string change, bool byHand)
    {
        var admin = await SeedAsync(state switch
        {
            "docked" => """{"apps":{"1":GATED}}""".Replace("GATED", WholeGated(), StringComparison.Ordinal),
            "moved" => """{"apps":{"1":GATED}}""".Replace("GATED", WholeGated("other"), StringComparison.Ordinal),
            "waiting" => """{"apps":{},"pairAgain":{"1":{"name":"One","gated":false}}}""",
            "waiting on the gate" => """{"apps":{},"pairAgain":{"1":{"name":"One","gated":true}}}""",
            "one unknown" => """{"apps":{"1":7}}""",
            _ => "{",
        }, byHand: byHand);
        var unknown = state.EndsWith("unknown", StringComparison.Ordinal);
        var before = await OnGateAsync();
        Assert.NotNull(before);
        switch (change)
        {
            case "Internal": await SaveAsync(admin, tab => tab.Type = TabType.Internal); break;
            case "new window": await SaveAsync(admin, tab => tab.Type = TabType.NewWindow); break;
            case "this window": await SaveAsync(admin, tab => (tab.Type, tab.SameWindow) = (TabType.NewWindow, true)); break;
            case "address": await SaveAsync(admin, tab => tab.Url = "https://else.example.com/"); break;
            case "address and Internal":
                await SaveAsync(admin, tab => tab.Url = "https://else.example.com/");
                await SaveAsync(admin, tab => tab.Type = TabType.Internal);
                break;
            case "off": await SaveAsync(admin, tab => tab.Enabled = false); break;
            case "who sees it":
                Assert.Null((await SaveAsync(admin, tab => tab.GroupId = GroupLevels.Admin)).Error);
                // One that somebody added on the Gate page has its own rules for who gets in.
                before = before with { Group = byHand ? before.Group : GroupLevels.Admin };
                break;
            case "api Internal": await SendAsync(HttpMethod.Patch, "/api/admin/v1/tabs/1", """{"opens":"homeport-page"}"""); break;
            case "api new window": await SendAsync(HttpMethod.Patch, "/api/admin/v1/tabs/1", """{"opens":"new-window"}"""); break;
            case "v2 Internal": await SendAsync(HttpMethod.Put, "/api/v2/tabs/1", """{"type":0}"""); break;
            case "delete":
                Assert.Equal(!unknown, (int)await SendAsync(HttpMethod.Delete, "/api/v2/tabs/1", null) < 300);
                // Deleting the tab takes its own app along, but never one somebody added.
                Assert.Equal(unknown || byHand ? before : null, await OnGateAsync());
                return;
            case "import":
                Assert.Contains(TabId, await InScopeAsync(services => DockApps.ForImportAsync(services.GetRequiredService<HomePortDb>(), Ct)));
                break;
            default:
                var whole = """{"apps":{"1":GATED}}""".Replace("GATED", WholeGated(), StringComparison.Ordinal);
                await _factory.UpdateAsync(db => db.Settings.Where(s => s.Name == DockApps.Section).ExecuteUpdateAsync(s => s.SetProperty(x => x.Json, whole), Ct));
                break;
        }

        Assert.Equal(before, await OnGateAsync());
        if ((await AppsAsync()).Damaged)
        {
            Assert.Null(await RepairAsync(admin));
        }

        Assert.Equal(before, await OnGateAsync());
        await SaveAsync(admin, tab => (tab.Type, tab.SameWindow, tab.Url) = (TabType.Iframe, false, "https://one.example.com/"));
        Assert.Equal(before, await OnGateAsync());
        await SaveAsync(admin, tab => tab.Type = TabType.Internal);
        Assert.Equal(before, await OnGateAsync());

        // Undock is the way out, in every state.
        Assert.Null(await InScopeAsync(services => DockConnect.UndockAsync(services, admin, TabId, Ct)));
        await SaveAsync(admin, tab => tab.Type = TabType.Internal);
        Assert.Equal(byHand ? before : null, await OnGateAsync());
    }

    /// <summary>A plan's import asks for the same approval as the import itself, and the approval page shows the frame the tab really gets.</summary>
    [Theory]
    [InlineData("""{"apps":{},"pairAgain":{"1":{"name":"One","gated":true}}}""")]
    [InlineData("{")]
    public async Task A_plan_knows_that_a_tab_waits(string stored)
    {
        var admin = await SeedAsync(stored);
        await _factory.UpdateAsync(db => db.Tabs.ExecuteUpdateAsync(s => s.SetProperty(t => t.IframeSecurity, IframeSecurity.Compatible), Ct));
        var (token, _) = await AdminApi.AdminApiTests.TokenAsync(_factory, await _factory.AddUserAsync("planner", GroupLevels.Admin), ApiToken.KindAgent, HomePort.Web.AdminApi.AgentScopes.ConfigPlan, HomePort.Web.AdminApi.AgentScopes.GateWrite);
        using var client = _factory.CreateClient();
        foreach (var on in new[] { true, false })
        {
            using var request = AdminApi.AdminApiTests.Request(HttpMethod.Post, "/api/admin/v1/plans", token);
            request.Content = JsonContent.Create(new { steps = new[] { new { op = "gate.import", body = new { format = "homeport-gate/1.1", apps = new[] { new { host = "one.example.com", enabled = on } } } } } });
            using var answer = await client.SendAsync(request, Ct);
            var text = await answer.Content.ReadAsStringAsync(Ct);
            Assert.True(answer.IsSuccessStatusCode, text);
            Assert.Equal(on ? "Normal" : "High", JsonElement.Parse(text).GetProperty("risk").GetString());
        }

        var shown = await InScopeAsync(services => HomePort.Web.Plans.PlanSnapshots.ReadAsync(
            AdminCall.ForPage(services, admin), [new(HomePort.Web.Plans.ItemRef.Tab, TabId)], new HashSet<int>(), Ct));
        Assert.Contains(("Referrer policy in effect", "no-referrer"), Assert.Single(shown).Fields);
        Assert.Contains(("Sandbox in effect", DockedTab.Nothing.Sandbox!), shown[0].Fields);
    }

    // The admin API with an Admin's own token, /api/v2 signed in.
    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string? body)
    {
        var user = await _factory.AddUserAsync("sender", GroupLevels.Admin);
        var token = path.StartsWith("/api/v2/", StringComparison.Ordinal) ? null : ApiTokenRules.Generate();
        if (token is not null)
        {
            await _factory.UpdateAsync(async db =>
            {
                db.ApiTokens.Add(new ApiToken
                {
                    Name = "sender", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), UserId = user.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
                    Scopes = ApiTokenScopes.Format([HomePort.Web.AdminApi.AgentScopes.ConfigApply, HomePort.Web.AdminApi.AgentScopes.AdminHigh]),
                });
                await db.SaveChangesAsync(Ct);
            });
        }

        using var client = token is null ? await Confirmed.ClientAsync(_factory, user) : _factory.CreateClient();
        using var request = AdminApi.AdminApiTests.Request(method, path, token);
        request.Content = body is null ? null : new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var answer = await client.SendAsync(request, Ct);
        // A token may not change a tab with an app of its own on the gate at all.
        Assert.True(answer.IsSuccessStatusCode || answer.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden, $"{answer.StatusCode}: {await answer.Content.ReadAsStringAsync(Ct)}");
        return answer.StatusCode;
    }

    private Task<Gate?> OnGateAsync() => InScopeAsync(async services =>
        await services.GetRequiredService<HomePortDb>().GatedApps.AsNoTracking().SingleOrDefaultAsync(Ct) is { } app
            ? new Gate(app.Id, app.Host, app.BackendUrl, app.MinGroupId, JsonSerializer.Serialize(app.HeaderRules), app.InjectBar) : null);

    private Task<AdminError?> DeleteGateAsync(CurrentUser admin) => InScopeAsync(async services =>
    {
        var db = services.GetRequiredService<HomePortDb>();
        return await GateAdmin.DeleteAppAsync(db, admin, TimeProvider.System, (await db.GatedApps.SingleAsync(Ct)).Id);
    });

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
            var was = tab.Type;
            change(tab);
            await db.SaveChangesAsync(Ct);
            result = await AppAddresses.SyncAsync(db, services, admin, TimeProvider.System, tab, request ?? new AppAddressRequest(), Confirmed.Done, was: was);
            return result.Item2;
        }, Ct);
        return result;
    });

    private async Task<CurrentUser> SeedAsync(string stored, bool gate = true, bool byHand = false)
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
                    Host = "one.example.com", BackendUrl = "http://192.0.2.3/", TabId = byHand ? null : TabId, MinGroupId = GroupLevels.User, InjectBar = false,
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
    private static string WholeGated(string host = "one")
    {
        var app = JsonSerializer.Deserialize<DockApp>(Entry(host), JsonSerializerOptions.Web)!;
        app.Gated = true;
        return JsonSerializer.Serialize(app, JsonSerializerOptions.Web);
    }

    private static string Entry(string host = "one")
    {
        var manifest = JsonNode.Parse(FakeDockApp.DefaultManifest)!;
        manifest["name"] = "One";
        return $$"""{"origin":"https://{{host}}.example.com","grants":"theme","manifest":{{JsonSerializer.Serialize(manifest.ToJsonString())}},{{DockUnreadableTests.FirstRelease}}}""";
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
