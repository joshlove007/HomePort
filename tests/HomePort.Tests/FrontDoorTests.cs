using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// A HomePort with the gate on and five tabs: SHIP (docked), Files (behind the gate, made for its tab), Wiki (a link to an
/// app added on the Gate page, without a tab of its own), Sonarr (an ordinary iframe tab in the Media category) and Docs
/// (a link). Each test picks the portal mode it needs.
/// </summary>
public sealed class FrontDoorFixture : IAsyncLifetime
{
    public const string PublicUrl = "https://portal.example.com";

    public HomePortFactory Factory { get; } = new() { Settings = [("HomePort:PublicUrl", PublicUrl)] };

    public async ValueTask InitializeAsync()
    {
        await Factory.UpdateAsync(async db =>
        {
            db.Categories.Add(new Category { CategoryId = 7, Name = "Media", Order = 1 });
            var ship = Tab("SHIP", "https://ship.example.test/", TabType.Iframe);
            var files = Tab("Files", "https://files.example.com/", TabType.NewWindow);
            db.Tabs.AddRange(ship, files, Tab("Sonarr", "https://sonarr.example.test/", TabType.Iframe, categoryId: 7), Tab("Docs", "https://docs.example.test/", TabType.NewWindow),
                Tab("Wiki", "https://wiki.example.com/start", TabType.NewWindow));
            await db.SaveChangesAsync();

            var settings = new SettingsStore(db, TimeProvider.System);
            var docks = await Web.Dock.DockApps.LoadAsync(settings, CancellationToken.None);
            docks.Apps[ship.Id] = new Web.Dock.DockApp { Origin = FakeDockApp.Origin, Manifest = FakeDockApp.DefaultManifest, Grants = "theme navigate" };
            await settings.SaveAsync(Web.Dock.DockApps.Section, docks);

            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            await settings.SaveAsync(GateSettings.Section, gate);
            db.GatedApps.Add(new GatedApp { Host = "files.example.com", BackendUrl = "http://127.0.0.1:9/", AllowLocalBackend = true, TabId = files.Id, InjectBar = true });
            db.GatedApps.Add(new GatedApp { Host = "wiki.example.com", BackendUrl = "http://127.0.0.1:9/", AllowLocalBackend = true });
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    private static Tab Tab(string name, string url, TabType type, int categoryId = 0) =>
        new() { Name = name, Url = url, Type = type, Enabled = true, GroupId = GroupLevels.User, CategoryId = categoryId, Image = "dashboard-icons::" + name.ToLowerInvariant() };

    public Task SetModeAsync(string mode) => Factory.UpdateAsync(db => PortalMode.SaveAsync(new SettingsStore(db, TimeProvider.System), mode, CancellationToken.None));

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
}

/// <summary>Front door only (docs/deploy.md): what the portal, the bar and the homepage routes show, and switching back.</summary>
public sealed class FrontDoorTests(FrontDoorFixture fixture) : IClassFixture<FrontDoorFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpClient> ClientAsync(int groupId) =>
        await fixture.Factory.SignedInClientAsync(await fixture.Factory.AddUserAsync("fd-" + Guid.NewGuid().ToString("N")[..8], groupId));

    [Fact]
    public void The_portal_mode_is_full_unless_it_says_front_door()
    {
        Assert.False(new PortalSettings().IsFrontDoor);
        Assert.True(new PortalSettings { Mode = " Front-Door " }.IsFrontDoor);
        Assert.False(new PortalSettings { Mode = "kiosk" }.IsFrontDoor);
        Assert.Equal(PortalMode.FrontDoor, PortalMode.Parse("FRONT-DOOR"));
        Assert.Equal(PortalMode.Full, PortalMode.Parse("full"));
        Assert.Null(PortalMode.Parse("frontdoor"));
        Assert.Null(PortalMode.Parse(null));
    }

    [Fact]
    public async Task The_front_door_lists_docked_and_gated_apps_and_hides_the_homepage_and_other_tabs()
    {
        await fixture.SetModeAsync(PortalMode.FrontDoor);
        using var user = await ClientAsync(GroupLevels.User);
        using var admin = await ClientAsync(GroupLevels.Admin);

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        using var hidden = await user.GetAsync(new Uri("/tab/Sonarr", UriKind.Relative), Ct);
        using var docked = await user.GetAsync(new Uri("/tab/SHIP", UriKind.Relative), Ct);
        var adminPage = await admin.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains("class=\"hp-frontdoor\"", page, StringComparison.Ordinal);
        Assert.Contains("class=\"hp-frontdoor-tile\" href=\"/tab/SHIP\"", page, StringComparison.Ordinal);
        Assert.Contains("href=\"https://files.example.com/\"", page, StringComparison.Ordinal);
        Assert.Contains("href=\"https://wiki.example.com/start\"", page, StringComparison.Ordinal);
        Assert.Contains("class=\"hp-frontdoor-tile\" href=\"/account\"", page, StringComparison.Ordinal);
        // Ordinary tabs, categories and the sidebar are gone from the page, the launcher and Ctrl K alike.
        Assert.DoesNotContain("Sonarr", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Docs", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Media", page, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"hp-sidebar\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-shell", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-launcher-toggle", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Apps behind the gate", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal(HttpStatusCode.OK, docked.StatusCode);
        Assert.Contains("data-dock-origin=\"https://ship.example.test\"", await docked.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Admins also see the front door's status, and Ctrl K leaves out the portal-only admin pages.
        Assert.Contains("Apps behind the gate", adminPage, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/gate\"", adminPage, StringComparison.Ordinal);
        Assert.Contains("HomePort passwords", adminPage, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/portal#mode\"", adminPage, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin/homepage\"", adminPage, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin/announcements\"", adminPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switching_back_to_the_full_portal_brings_back_everything_it_hid()
    {
        await fixture.Factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(PortalSettings.Section, new PortalSettings { NavigationStyle = PortalNavigation.Sidebar, IconBackgrounds = "subtle" }, Ct);
        });
        await fixture.SetModeAsync(PortalMode.FrontDoor);
        await fixture.SetModeAsync(PortalMode.Full);
        using var admin = await ClientAsync(GroupLevels.Admin);

        var page = await admin.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var settings = await fixture.Factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<PortalSettings>(PortalSettings.Section, Ct));

        Assert.False(settings.IsFrontDoor);
        Assert.Equal("subtle", settings.IconBackgrounds);
        Assert.Contains("data-hp-shell", page, StringComparison.Ordinal);
        Assert.Contains("id=\"hp-sidebar\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-tab=\"Sonarr\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-category=\"Media\"", page, StringComparison.Ordinal);
        Assert.Contains("href=\"https://docs.example.test/\"", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/homepage\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"hp-frontdoor\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_bars_launcher_on_a_gated_app_lists_the_docked_and_gated_apps()
    {
        await fixture.SetModeAsync(PortalMode.FrontDoor);
        var user = await fixture.Factory.AddUserAsync("fd-bar-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var signIn = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        var cookie = SigninFixture.OverHttps(SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{BarApps.Path}?host=files.example.com", UriKind.Relative));
        request.Headers.Host = "portal.example.com";
        request.Headers.TryAddWithoutValidation("Origin", "https://files.example.com");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);

        using var response = await client.SendAsync(request, Ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var apps = json.RootElement.GetProperty("groups").EnumerateArray().SelectMany(group => group.GetProperty("apps").EnumerateArray())
            .Select(app => (app.GetProperty("name").GetString(), app.GetProperty("url").GetString())).ToList();
        Assert.Equal([("SHIP", "https://portal.example.com/tab/SHIP"), ("Files", "https://files.example.com/"), ("Wiki", "https://wiki.example.com/start")], apps);
    }

    [Fact]
    public async Task The_homepage_routes_answer_as_switched_off_on_the_front_door()
    {
        await fixture.Factory.UpdateAsync(async db =>
        {
            if (!await db.HomepageItems.AnyAsync(item => item.Type == "speedtest", Ct))
            {
                db.HomepageItems.Add(new HomepageItem { Type = "speedtest", Enabled = true, RequiredGroupId = GroupLevels.Guest });
                await db.SaveChangesAsync(Ct);
            }
        });
        using var user = await ClientAsync(GroupLevels.User);

        await fixture.SetModeAsync(PortalMode.FrontDoor);
        var frontDoor = await CompatCalls.GetAsync(user, "/api/v2/homepage/speedtest/data");
        await fixture.SetModeAsync(PortalMode.Full);
        var full = await CompatCalls.GetAsync(user, "/api/v2/homepage/speedtest/data");

        frontDoor.AssertError(HttpStatusCode.Conflict, "homepageSpeedtestEnabled module is not enabled");
        full.AssertError(HttpStatusCode.UnprocessableEntity, "speedtestURL was not supplied");
    }

    [Fact]
    public void Front_door_leaves_the_portal_only_pages_out_of_the_admin_menu()
    {
        var frontDoor = AdminNav.ForMode(AdminNav.Items, frontDoor: true).Select(item => item.Href).ToList();

        Assert.Equal(AdminNav.Items.Count, AdminNav.ForMode(AdminNav.Items, frontDoor: false).Count);
        Assert.DoesNotContain(AdminNav.HomepagePath, frontDoor);
        Assert.DoesNotContain(AdminNav.AnnouncementsPath, frontDoor);
        Assert.DoesNotContain(frontDoor, href => AdminNav.HomepageSettingsAt(href) is not null);
        Assert.Contains("/admin/tabs", frontDoor);
        Assert.Contains("/admin/gate", frontDoor);
        Assert.Contains(PortalSettingsPage.Path, frontDoor);
        Assert.Contains(PortalSettingsPage.ModeHref, frontDoor);
    }
}
