using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Gated apps shown without a tab (docs/gate.md "On the start page"), apps in maintenance, and switching every dot at once.</summary>
public sealed partial class StartPageAppsTests(FrontDoorFixture fixture) : IClassFixture<FrontDoorFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    private async Task<HttpClient> ClientAsync(int groupId) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync("sp-" + Guid.NewGuid().ToString("N")[..8], groupId));

    private static GatedApp App(string host, Action<GatedApp>? change = null)
    {
        var app = new GatedApp { Host = host, BackendUrl = "http://127.0.0.1:9/", AllowLocalBackend = true, MinGroupId = GroupLevels.User, ShowOnStartPage = true };
        change?.Invoke(app);
        return app;
    }

    // Each test starts with only the fixture's own apps and the ones it adds.
    private async Task SetUpAsync(string mode, IReadOnlyList<GatedApp> apps, params Tab[] tabs)
    {
        await fixture.SetModeAsync(mode);
        await Factory.UpdateAsync(async db =>
        {
            await db.GatedApps.Where(app => app.Host != "files.example.com" && app.Host != "wiki.example.com").ExecuteDeleteAsync(Ct);
            await db.Tabs.Where(tab => tab.Name.StartsWith("Extra")).ExecuteDeleteAsync(Ct);
            db.GatedApps.AddRange(apps);
            db.Tabs.AddRange(tabs);
            await db.SaveChangesAsync(Ct);
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
    }

    /// <summary>The menu's names and addresses, from the launcher (each entry's tooltip is its full name).</summary>
    private static List<(string Name, string Href)> Launcher(string page) =>
        [.. Tile().Matches(page).Select(match => (WebUtility.HtmlDecode(match.Groups["title"].Value), WebUtility.HtmlDecode(match.Groups["href"].Value)))];

    [GeneratedRegex("""<a class="hp-launcher-tile"[^>]*?href="(?<href>[^"]*)"[^>]*?title="(?<title>[^"]*)">""")]
    private static partial Regex Tile();

    [Theory]
    [InlineData(PortalMode.FrontDoor)]
    [InlineData(PortalMode.Full)]
    public async Task Apps_without_a_tab_show_to_the_people_the_gate_lets_in(string mode)
    {
        await SetUpAsync(mode,
        [
            App("guide-book.example.com", app => app.InjectBar = true),
            App("notes.example.com"),
            App("notes.example.org"),
            App("portal.example.com", app => (app.PathPrefix, app.SameOriginConfirmed) = ("/reader", true)),
            App("open.example.com", app => app.Mode = GateMode.Open),
            App("vault.example.com", app => app.MinGroupId = GroupLevels.Admin),
            App("home.example.com", app => app.Mode = GateMode.LanOnly),
            App("quiet.example.com", app => app.ShowOnStartPage = false),
            App("off.example.com", app => app.Enabled = false),
        ]);
        await Factory.UpdateAsync(async db =>
        {
            // The fixture's Wiki tab opens this one already.
            await db.GatedApps.Where(app => app.Host == "wiki.example.com").ExecuteUpdateAsync(set => set.SetProperty(app => app.ShowOnStartPage, true), Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(PortalSettings.Section, new PortalSettings { Mode = mode, NavigationStyle = PortalNavigation.Launcher }, Ct);
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var user = await ClientAsync(GroupLevels.User);
        using var admin = await ClientAsync(GroupLevels.Admin);
        using var guest = Factory.CreateClient();

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var entries = Launcher(page);
        var adminEntries = Launcher(await admin.GetStringAsync(new Uri("/", UriKind.Relative), Ct));

        (string, string)[] expected =
        [
            ("Guide Book", "https://guide-book.example.com/"), ("notes.example.com", "https://notes.example.com/"), ("notes.example.org", "https://notes.example.org/"),
            ("Open", "https://open.example.com/"), ("Reader", "https://portal.example.com/reader/"),
        ];
        Assert.Equal(expected, entries.Where(entry => expected.Contains(entry)));
        Assert.Equal(["https://wiki.example.com/start"], entries.Select(entry => entry.Href).Where(href => href.Contains("wiki", StringComparison.Ordinal)));
        foreach (var host in new[] { "vault", "home", "quiet", "off" })
        {
            Assert.DoesNotContain($"https://{host}.example.com", page, StringComparison.Ordinal);
        }

        Assert.Contains(("Vault", "https://vault.example.com/"), adminEntries);
        // The bar is a way back, so that app takes over the window; the others open a new one.
        Assert.Matches("""href="https://guide-book\.example\.com/" rel="noopener" title""", page);
        Assert.Matches("""href="https://open\.example\.com/" target="_blank" rel="noopener" title""", page);
        Assert.Equal(mode == PortalMode.FrontDoor, page.Contains("class=\"hp-frontdoor-tile\"", StringComparison.Ordinal));

        // Guests aren't told, not even about the app that needs no sign-in.
        Assert.DoesNotContain("open.example.com", await guest.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Equal("{}", await guest.GetStringAsync(new Uri(TabsEndpoints.HealthPath, UriKind.Relative), Ct));
    }

    [Fact]
    public async Task An_app_named_like_a_tab_shows_its_address()
    {
        await SetUpAsync(PortalMode.FrontDoor, [App("files.example.org")]);
        using var user = await ClientAsync(GroupLevels.User);

        var entries = Launcher(await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct));

        Assert.Contains(("Files", "https://files.example.com/"), entries);
        Assert.Contains(("files.example.org", "https://files.example.org/"), entries);
    }

    [Fact]
    public async Task A_path_tab_the_front_door_hides_doesnt_hide_its_app_too()
    {
        var app = App("portal.example.com", app => (app.PathPrefix, app.SameOriginConfirmed) = ("/reader", true));
        await SetUpAsync(PortalMode.FrontDoor, [app],
            new Tab { Name = "Extra reader", Url = "/reader/", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User });
        using var user = await ClientAsync(GroupLevels.User);

        var frontDoor = Launcher(await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct));
        await fixture.SetModeAsync(PortalMode.Full);
        var full = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains(("Reader", "https://portal.example.com/reader/"), frontDoor);
        Assert.Contains("Extra reader", full, StringComparison.Ordinal);
        Assert.DoesNotContain("https://portal.example.com/reader/", full, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_app_in_maintenance_stays_visible_and_is_off()
    {
        var paint = App("paint.example.com", app => app.Maintenance = true);
        var vault = App("vault.example.com", app => (app.Maintenance, app.MinGroupId) = (true, GroupLevels.Admin));
        var asks = new Tab { Name = "Extra asks", Url = "https://quiet.example.com/", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Ping = true };
        var silent = new Tab { Name = "Extra silent", Url = "https://quiet.example.com/two", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User };
        await SetUpAsync(PortalMode.FrontDoor, [paint, vault, App("quiet.example.com", app => app.Maintenance = true)], asks, silent);
        await Factory.Services.GetRequiredService<GateHealth>().CheckAllAsync(Ct);
        using var user = await ClientAsync(GroupLevels.User);

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        using var states = JsonDocument.Parse(await user.GetStringAsync(new Uri(TabsEndpoints.HealthPath, UriKind.Relative), Ct));

        Assert.Contains($"data-hp-health=\"-{paint.Id}\" data-health=\"off\" href=\"https://paint.example.com/\"", page, StringComparison.Ordinal);
        Assert.Contains("(off, in maintenance)", page, StringComparison.Ordinal);
        Assert.Contains($"data-hp-health=\"{asks.Id}\" data-health=\"off\" href", page, StringComparison.Ordinal);
        Assert.Contains($"data-hp-health=\"{silent.Id}\" data-health=\"off\" data-hp-health-off-only", page, StringComparison.Ordinal);
        Assert.DoesNotContain("vault.example.com", page, StringComparison.Ordinal);
        foreach (var id in new[] { -paint.Id, asks.Id, silent.Id })
        {
            Assert.Equal("off", states.RootElement.GetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetString());
        }

        await Factory.UpdateAsync(db => db.GatedApps.ExecuteUpdateAsync(set => set.SetProperty(app => app.Maintenance, false), Ct));
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var after = JsonDocument.Parse(await user.GetStringAsync(new Uri(TabsEndpoints.HealthPath, UriKind.Relative), Ct));
        Assert.NotEqual("off", after.RootElement.GetProperty(asks.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetString());
        Assert.False(after.RootElement.TryGetProperty(silent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), out _));
    }

    [Fact]
    public async Task A_tab_whose_app_is_turned_off_says_off_to_the_people_it_would_let_in()
    {
        static Tab New(string name, string url, bool ping = false) =>
            new() { Name = "Extra " + name, Url = url, Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Ping = ping };
        static void TurnOff(GatedApp app) => app.Enabled = false;
        var asks = New("asks", "https://paint.example.com/", ping: true);
        var silent = New("silent", "https://paint.example.com/two");
        var path = New("path", "/reader/");
        var secret = New("secret", "https://vault.example.com/", ping: true);
        await SetUpAsync(PortalMode.Full,
        [
            App("paint.example.com", TurnOff), App("vault.example.com", app => (app.Enabled, app.MinGroupId) = (false, GroupLevels.Admin)),
            App("portal.example.com", app => (app.PathPrefix, app.SameOriginConfirmed, app.Enabled) = ("/reader", true, false)),
        ], asks, silent, path, secret);
        using var user = await ClientAsync(GroupLevels.User);

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        using var states = JsonDocument.Parse(await user.GetStringAsync(new Uri(TabsEndpoints.HealthPath, UriKind.Relative), Ct));

        foreach (var tab in new[] { asks, silent, path })
        {
            Assert.Equal("disabled", State(states, tab));
        }

        Assert.Contains($"data-hp-health=\"{silent.Id}\" data-health=\"disabled\" data-hp-health-off-only", page, StringComparison.Ordinal);
        Assert.Null(State(states, secret));
        // Turned off, it has no entry of its own, and the gate still doesn't serve it.
        Assert.Null(Factory.Services.GetRequiredService<GateConfig>().MatchForwardAuth("paint.example.com"));
        Assert.DoesNotContain("data-hp-health=\"-", page, StringComparison.Ordinal);

        await Factory.UpdateAsync(db => db.GatedApps.ExecuteUpdateAsync(set => set.SetProperty(app => app.Enabled, true), Ct));
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var after = JsonDocument.Parse(await user.GetStringAsync(new Uri(TabsEndpoints.HealthPath, UriKind.Relative), Ct));
        Assert.NotEqual("disabled", State(after, asks));
        Assert.Null(State(after, silent));

        static string? State(JsonDocument states, Tab tab) =>
            states.RootElement.TryGetProperty(tab.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), out var state) ? state.GetString() : null;
    }

    [Fact]
    public async Task Every_tab_the_gate_checks_gets_its_dot_at_once_and_loses_it_again()
    {
        static Tab New(string name, string url, bool enabled = true, bool ping = false, TabType type = TabType.NewWindow) =>
            new() { Name = "Extra " + name, Url = url, Type = type, Enabled = enabled, GroupId = GroupLevels.User, Ping = ping };
        var framed = New("framed", "https://quiet.example.com/", type: TabType.Iframe);
        var path = New("path", "/reader/");
        var domain = New("domain", "https://{domain}/reader/");
        var already = New("already", "https://quiet.example.com/", ping: true);
        var elsewhere = New("elsewhere", "https://elsewhere.example.net/");
        var elsewhereOn = New("elsewhere on", "https://elsewhere.example.net/", ping: true);
        var disabled = New("disabled", "https://quiet.example.com/", enabled: false);
        var gone = New("app off", "https://off.example.com/");
        await SetUpAsync(PortalMode.Full,
        [
            App("quiet.example.com"), App("off.example.com", app => app.Enabled = false),
            App("portal.example.com", app => (app.PathPrefix, app.SameOriginConfirmed) = ("/reader", true)),
        ], framed, path, domain, already, elsewhere, elsewhereOn, disabled, gone);
        var gate = Factory.Services.GetRequiredService<GateConfig>();
        var admin = await Factory.AddUserAsync("sp-dots", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, admin.GroupId, null);

        var found = TabDots.Checked(await TabsAsync(), gate);
        await Factory.UpdateAsync(db => TabDots.SetAsync(db, caller, TimeProvider.System, [.. found.Select(tab => tab.Id)], on: true, Ct));
        var on = await TabsAsync();
        // Nothing left to change: no entry either.
        await Factory.UpdateAsync(db => TabDots.SetAsync(db, caller, TimeProvider.System, [.. found.Select(tab => tab.Id)], on: true, Ct));
        await Factory.UpdateAsync(db => TabDots.SetAsync(db, caller, TimeProvider.System, [.. found.Select(tab => tab.Id)], on: false, Ct));
        var off = await TabsAsync();
        var audit = await Factory.QueryAsync(db => db.AuditLog.Where(entry => entry.Action == "tab.dots").OrderBy(entry => entry.Id).Select(entry => entry.Detail!).ToListAsync(Ct));

        Assert.Equal(new[] { already.Id, domain.Id, framed.Id, path.Id }.Order(), found.Where(tab => tab.Name.StartsWith("Extra", StringComparison.Ordinal)).Select(tab => tab.Id).Order());
        Assert.All(on, tab => Assert.Equal(found.Any(f => f.Id == tab.Id) || tab.Id == elsewhereOn.Id, tab.Ping));
        Assert.All(off, tab => Assert.Equal(tab.Id == elsewhereOn.Id, tab.Ping));
        Assert.Equal(2, audit.Count);
        // The one that already had its dot isn't a change; switching off takes them all.
        Assert.StartsWith($"Up/down dots on for {found.Count - 1} tabs: ", audit[0], StringComparison.Ordinal);
        Assert.Contains($"{framed.Id} 'Extra framed'", audit[0], StringComparison.Ordinal);
        Assert.StartsWith($"Up/down dots off for {found.Count} tabs: ", audit[1], StringComparison.Ordinal);

        Task<List<Tab>> TabsAsync() => Factory.QueryAsync(db => db.Tabs.AsNoTracking().ToListAsync(Ct));
    }
}
