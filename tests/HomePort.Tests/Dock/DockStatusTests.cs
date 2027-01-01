using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Hosting;

namespace HomePort.Tests.Dock;

/// <summary>Status reads (protocol §8.4): which pages read, from where, and what their Content-Security-Policy lets them reach.</summary>
public sealed class DockStatusTests : IClassFixture<HomePortFactory>
{
    private const string Guid = "04030201-0605-0807-090a-0b0c0d0e0f10";

    private readonly HomePortFactory _factory;

    public DockStatusTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The fake app docked in a tab everyone signed in sees, granted <paramref name="grants"/>, with a status endpoint.</summary>
    private async Task DockAsync(string grants = "theme status", string surfaces = "", HomePortFactory? factory = null)
    {
        factory ??= _factory;
        var node = JsonNode.Parse(FakeDockApp.DefaultManifest)!.AsObject();
        node["capabilities"]!.AsArray().Add("status");
        node["capabilities"]!.AsArray().Add("surfaces");
        node["status"] = JsonNode.Parse("""{ "path": "/api/dock/v1/status" }""");
        node["links"] = JsonNode.Parse("""[{ "rel": "signin", "path": "/signin" }]""");
        node["surfaces"] = JsonNode.Parse("""{ "account.security": { "path": "/dock/surface/security" } }""");
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(LdapSettings.Section, new LdapSettings { Mode = LdapSettings.External, DirectoryType = "activeDirectory" }, Ct);
            db.Tabs.RemoveRange(db.Tabs.Where(t => t.Name == "Status SHIP"));
            var tab = new Tab { Name = "Status SHIP", Url = FakeDockApp.Origin + "/", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            var apps = new DockApps();
            apps.Apps[tab.Id] = new DockApp { Origin = FakeDockApp.Origin, Manifest = node.ToJsonString(), Grants = grants, Surfaces = surfaces };
            await settings.SaveAsync(DockApps.Section, apps, Ct);
        });
    }

    private async Task<HttpClient> SignedInAsync(int group, bool directoryId = true)
    {
        var user = await _factory.AddUserAsync("status-" + System.Guid.NewGuid().ToString("N")[..6], group);
        if (directoryId)
        {
            await _factory.UpdateAsync(async db =>
            {
                (await db.Users.FindAsync([user.Id], Ct))!.DirectoryObjectId = System.Guid.NewGuid();
                await db.SaveChangesAsync(Ct);
            });
        }

        var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://homepage.example.test"), AllowAutoRedirect = false,
        });
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        return client;
    }

    private static string ConnectSrc(HttpResponseMessage response) =>
        response.Headers.GetValues("Content-Security-Policy").Single().Split(';').Select(d => d.Trim()).Single(d => d.StartsWith("connect-src", StringComparison.Ordinal));

    [Fact]
    public void Connect_src_takes_exact_origins_only()
    {
        var csp = SecurityHeaders.BuildContentSecurityPolicy([], connectSources: ["https://ship.example.test/", "*", "https:", "https://ship.example.test/api"]);

        Assert.Contains("connect-src 'self' https://ship.example.test;", csp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_pages_may_read_status_from_the_app_but_plan_pages_may_not()
    {
        await DockAsync();
        using var client = await SignedInAsync(GroupLevels.Admin);

        using var users = await client.GetAsync(new Uri("/admin/users", UriKind.Relative), Ct);
        using var overview = await client.GetAsync(new Uri("/admin", UriKind.Relative), Ct);
        using var plans = await client.GetAsync(new Uri("/admin/plans", UriKind.Relative), Ct);
        var html = await users.Content.ReadAsStringAsync(Ct);

        // Admin pages change in place, so whichever was loaded first must reach the app for the user list.
        Assert.Equal("connect-src 'self' https://ship.example.test", ConnectSrc(users));
        Assert.Equal("connect-src 'self' https://ship.example.test", ConnectSrc(overview));
        Assert.Equal("connect-src 'self'", ConnectSrc(plans));
        Assert.Contains("data-url=\"https://ship.example.test/api/dock/v1/status\"", html, StringComparison.Ordinal);
        Assert.Contains("data-signin=\"https://ship.example.test/signin?dock_standalone=1\"", html, StringComparison.Ordinal);
        Assert.Matches("data-hp-dock-status-id=\"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\"", html);
    }

    [Theory]
    [InlineData("io.github.joshlove007.ship", "", "https://ship.example.test/settings/Authenticator?dock_standalone=1")]
    [InlineData("io.github.joshlove007.ship", "https://ship.example.test/ship/", "https://ship.example.test/ship/settings/Authenticator?dock_standalone=1")]
    [InlineData("com.example.other", "", null)]
    public async Task Only_SHIP_gets_a_link_to_its_second_factor_settings(string id, string manifestBase, string? expected)
    {
        await DockAsync();
        await _factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            var apps = await DockApps.LoadAsync(store, Ct);
            var app = apps.Apps.Single().Value;
            var manifest = JsonNode.Parse(app.Manifest)!.AsObject();
            manifest["id"] = id;
            app.Manifest = manifest.ToJsonString();
            app.ManifestBase = manifestBase.Length == 0 ? null : manifestBase;
            await store.SaveAsync(DockApps.Section, apps, Ct);
        });

        var source = await _factory.QueryAsync(db => DockStatus.FindAsync(db, new SettingsStore(db, TimeProvider.System), GroupLevels.Admin, new Uri("https://homepage.example.test"), Ct));

        Assert.Equal(expected, Assert.IsType<DockStatusSource>(source).MfaFixUrl);
    }

    [Fact]
    public async Task Without_the_status_grant_nothing_reads_and_nothing_may_connect()
    {
        await DockAsync(grants: "theme");
        using var client = await SignedInAsync(GroupLevels.Admin);

        using var users = await client.GetAsync(new Uri("/admin/users", UriKind.Relative), Ct);

        Assert.Equal("connect-src 'self'", ConnectSrc(users));
        Assert.DoesNotContain("data-hp-dock-status-source", await users.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stale_cross_site_grant_is_skipped_for_a_working_same_site_source()
    {
        await DockAsync();
        await _factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            var apps = await DockApps.LoadAsync(store, Ct);
            var existing = apps.Apps.Single();
            var cross = new Tab { Id = -1, Name = "Cross site", Url = "https://ship.other.test/", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
            db.Tabs.Add(cross);
            await db.SaveChangesAsync(Ct);
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(existing.Value.Manifest)!.AsObject();
            apps.Apps[cross.Id] = new DockApp { Origin = "https://ship.other.test", Manifest = manifest.ToJsonString(), Grants = "status" };
            await store.SaveAsync(DockApps.Section, apps, Ct);
        });
        var host = new Uri("https://homepage.example.test");
        var source = await _factory.QueryAsync(db => DockStatus.FindAsync(db, new SettingsStore(db, TimeProvider.System), GroupLevels.User, host, Ct));
        Assert.Equal(FakeDockApp.Origin, source?.Origin);
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.RemoveRange(db.Tabs.Where(t => t.Id == -1));
            await db.SaveChangesAsync(Ct);
            var store = new SettingsStore(db, TimeProvider.System);
            var apps = await DockApps.LoadAsync(store, Ct);
            apps.Apps.Remove(-1);
            await store.SaveAsync(DockApps.Section, apps, Ct);
        });
    }

    [Fact]
    public async Task An_alias_page_uses_its_actual_origin_not_the_configured_public_url()
    {
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://homepage.example.test"), ("HomePort:AdditionalHosts:0", "home.other.test")],
        };
        await DockAsync(factory: factory);
        var user = await factory.AddUserAsync("status-alias", GroupLevels.Admin);
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://home.other.test"), AllowAutoRedirect = false,
        });
        using var signin = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        signin.EnsureSuccessStatusCode();

        using var users = await client.GetAsync(new Uri("/admin/users", UriKind.Relative), Ct);

        Assert.Equal("connect-src 'self'", ConnectSrc(users));
        Assert.DoesNotContain("data-hp-dock-status-source", await users.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_person_reads_their_own_status_when_the_apps_card_isnt_there()
    {
        await DockAsync();
        using var client = await SignedInAsync(GroupLevels.User);

        using var security = await client.GetAsync(new Uri("/account/security", UriKind.Relative), Ct);
        var html = await security.Content.ReadAsStringAsync(Ct);

        Assert.Equal("connect-src 'self' https://ship.example.test", ConnectSrc(security));
        Assert.Matches("data-self=\"[0-9a-f-]{36}\"", html);
    }

    [Fact]
    public async Task The_apps_password_card_covers_the_persons_own_status()
    {
        await DockAsync(grants: "theme status surfaces", surfaces: "account.security");
        using var client = await SignedInAsync(GroupLevels.User);

        using var security = await client.GetAsync(new Uri("/account/security", UriKind.Relative), Ct);

        Assert.Equal("connect-src 'self'", ConnectSrc(security));
        Assert.DoesNotContain("data-self", await security.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_objectGUID_no_own_status()
    {
        await DockAsync();
        using var client = await SignedInAsync(GroupLevels.User, directoryId: false);

        using var security = await client.GetAsync(new Uri("/account/security", UriKind.Relative), Ct);

        Assert.Equal("connect-src 'self'", ConnectSrc(security));
    }

    [Theory]
    [InlineData("https://ship.example.test", "https://homepage.example.test/", true)]
    [InlineData("https://ship.example.test", "https://homepage.other.test/", false)]
    [InlineData("https://ship.example.test", "http://homepage.example.test/", false)]
    [InlineData("http://ship.example.test", "https://homepage.example.test/", false)]
    public void Status_needs_https_on_both_sides_and_the_same_site(string app, string host, bool possible)
    {
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"pairing\"", "\"status\": {\"path\": \"/api/status\"}, \"pairing\"", StringComparison.Ordinal), app, out _)!;

        Assert.Equal(possible, DockStatus.Possible(manifest, new Uri(host)));
    }
}
