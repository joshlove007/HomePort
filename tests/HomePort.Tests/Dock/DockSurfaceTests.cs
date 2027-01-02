using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Dock;

namespace HomePort.Tests.Dock;

/// <summary>Surfaces (protocol §8.3) on HomePort's own pages: who gets them, and what the frame carries.</summary>
public sealed class DockSurfaceTests : IClassFixture<HomePortFactory>
{
    private const string Guid = "04030201-0605-0807-090a-0b0c0d0e0f10";

    private readonly HomePortFactory _factory;

    public DockSurfaceTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ManifestWithSurfaces()
    {
        var node = JsonNode.Parse(FakeDockApp.DefaultManifest)!.AsObject();
        node["capabilities"]!.AsArray().Add("surfaces");
        node["surfaces"] = JsonNode.Parse("""
            { "account.profile": { "path": "/dock/surface/profile" },
              "account.security": { "path": "/dock/surface/security", "minHeight": 160 },
              "admin.user": { "path": "/dock/surface/user", "minHeight": 200 } }
            """);
        return node.ToJsonString();
    }

    /// <summary>A tab docked with the fake app, seen by <paramref name="group"/> and up, granted <paramref name="surfaces"/>.</summary>
    private async Task DockAsync(int group, string surfaces, string grants = "theme navigate surfaces")
    {
        await _factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(LdapSettings.Section, new LdapSettings { Mode = LdapSettings.External, DirectoryType = "activeDirectory" }, Ct);
            var stale = db.Tabs.Where(t => t.Name.StartsWith("Surface SHIP"));
            db.Tabs.RemoveRange(stale);
            var tab = new Tab { Name = "Surface SHIP", Url = FakeDockApp.Origin + "/", Image = "dashboard-icons::ship", Enabled = true, GroupId = group, Type = TabType.Iframe };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            var apps = new DockApps();
            apps.Apps[tab.Id] = new DockApp
            {
                Origin = FakeDockApp.Origin,
                Manifest = ManifestWithSurfaces(),
                Grants = grants,
                Surfaces = surfaces,
                Sandbox = "allow-downloads",
                Permissions = "clipboard-write",
                Paired = new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            };
            await settings.SaveAsync(DockApps.Section, apps, Ct);
        });
    }

    private async Task<HttpClient> SignedInAsync(int group, Guid? directoryId = null)
    {
        var user = await _factory.AddUserAsync("surface-" + System.Guid.NewGuid().ToString("N")[..6], group);
        if (directoryId is not null)
        {
            await _factory.UpdateAsync(async db =>
            {
                (await db.Users.FindAsync([user.Id], Ct))!.DirectoryObjectId = directoryId;
                await db.SaveChangesAsync(Ct);
            });
        }

        return await _factory.SignedInClientAsync(user);
    }

    [Fact]
    public async Task The_password_card_comes_from_the_docked_app_when_the_directory_owns_the_password()
    {
        await DockAsync(GroupLevels.User, "account.security");
        using var client = await SignedInAsync(GroupLevels.User);

        using var response = await client.GetAsync(new Uri("/account/security", UriKind.Relative), Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Contains("data-dock-surface=\"account.security\"", html, StringComparison.Ordinal);
        Assert.Contains("data-dock-paired=\"1798848000000\"", html, StringComparison.Ordinal);
        Assert.Contains("src=\"https://ship.example.test/dock/surface/security\"", html, StringComparison.Ordinal);
        Assert.Contains("data-dock-grants=\"theme surfaces\"", html, StringComparison.Ordinal);
        Assert.Contains("sandbox=\"allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads\"", html, StringComparison.Ordinal);
        Assert.Contains("name=\"dock-v1\"", html, StringComparison.Ordinal);
        Assert.Contains("height: 160px", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Managed by your directory", html, StringComparison.Ordinal);
        Assert.Equal("same-origin-allow-popups", response.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
    }

    [Fact]
    public async Task A_docked_profile_has_one_avatar_and_name_and_the_local_profile_keeps_its_own()
    {
        await DockAsync(GroupLevels.User, "account.profile");
        using var client = await SignedInAsync(GroupLevels.User);

        var docked = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);

        Assert.Contains("data-dock-surface=\"account.profile\"", docked, StringComparison.Ordinal);
        Assert.Contains("<h1>Profile</h1>", docked, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"hp-profile-avatar\"", docked, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"profile-name\"", docked, StringComparison.Ordinal);
        // HomePort doesn't follow this app, so its account is another one, and the page says whose it is.
        Assert.Matches("<h2 id=\"profile-directory\">Your details in [^<]+</h2>", docked);

        await DockAsync(GroupLevels.User, "");
        var local = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);
        Assert.Contains("class=\"hp-profile-avatar\"", local, StringComparison.Ordinal);
        Assert.Contains("id=\"profile-name\"", local, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_docked_security_card_owns_two_factor_and_the_separate_HomePort_factor_is_explicit()
    {
        await DockAsync(GroupLevels.User, "account.security");
        using var client = await SignedInAsync(GroupLevels.User);

        var docked = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        Assert.Contains("data-dock-surface=\"account.security\"", docked, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"security-2fa\"", docked, StringComparison.Ordinal);
        Assert.DoesNotContain("Set up two-factor sign-in", docked, StringComparison.Ordinal);
        Assert.Matches("<h2 id=\"security-password\">Password and sign-in in [^<]+</h2>", docked);
        Assert.Contains("Manage HomePort's separate password sign-in factor", docked, StringComparison.Ordinal);

        var manage = await client.GetStringAsync(new Uri("/account/security?homeport-2fa=1", UriKind.Relative), Ct);
        Assert.Contains("id=\"security-2fa\"", manage, StringComparison.Ordinal);
        Assert.Contains("Set up two-factor sign-in", manage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dock-surface", manage, StringComparison.Ordinal);
        Assert.Contains("Back to Security", manage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task People_who_cant_open_the_tab_get_HomePorts_own_card()
    {
        await DockAsync(GroupLevels.CoAdmin, "account.security");
        using var client = await SignedInAsync(GroupLevels.User);

        var html = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);

        Assert.DoesNotContain("data-dock-surface", html, StringComparison.Ordinal);
        Assert.Contains("Managed by your directory", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_surface_the_pairing_didnt_grant_never_shows()
    {
        await DockAsync(GroupLevels.User, "account.profile");
        using var client = await SignedInAsync(GroupLevels.User, System.Guid.Parse(Guid));

        var security = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        var profile = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);

        Assert.DoesNotContain("data-dock-surface", security, StringComparison.Ordinal);
        Assert.Contains("data-dock-surface=\"account.profile\"", profile, StringComparison.Ordinal);
        // The profile card never names anyone: the app shows whoever is signed in to it.
        Assert.DoesNotContain(Guid, profile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_directory_account_without_an_object_id_still_gets_the_profile_card()
    {
        await DockAsync(GroupLevels.User, "account.profile");
        using var client = await SignedInAsync(GroupLevels.User);

        Assert.Contains("data-dock-surface=\"account.profile\"", await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_pages_allow_the_user_editor_cards_sign_in_popup()
    {
        await DockAsync(GroupLevels.User, "");
        using var client = await SignedInAsync(GroupLevels.Admin);

        using var response = await client.GetAsync(new Uri("/admin/users", UriKind.Relative), Ct);

        Assert.Equal("same-origin-allow-popups", response.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
    }

    [Fact]
    public async Task Without_the_surfaces_capability_no_surface_shows()
    {
        await DockAsync(GroupLevels.User, "account.security", grants: "theme navigate");
        using var client = await SignedInAsync(GroupLevels.User);

        Assert.DoesNotContain("data-dock-surface", await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("activeDirectory", Guid)]
    [InlineData("openLdap", null)]
    public async Task Only_an_Active_Directory_objectGUID_is_a_subject(string directory, string? expected)
    {
        string? subject = null;
        await _factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(LdapSettings.Section, new LdapSettings { DirectoryType = directory }, Ct);
            subject = await DockSurfaces.SubjectAsync(settings, System.Guid.Parse(Guid), Ct);
        });

        Assert.Equal(expected, subject);
    }

    [Theory]
    [InlineData("container", "Rigging_1.2-name", "Rigging_1.2-name")]
    [InlineData("container", "/rigging", null)]
    [InlineData("project", "rigging.v1", "rigging.v1")]
    [InlineData("project", "Rigging", null)]
    [InlineData("hostname", "RIGGING.Example.test", "rigging.example.test")]
    [InlineData("hostname", "192.168.1.10", null)]
    [InlineData("hostname", "rigging.example.test.", null)]
    [InlineData("hostname", "rigging.example.test:443", null)]
    [InlineData("hostname", "bad_label.example.test", null)]
    public void Typed_subjects_are_complete_and_limited_to_the_declared_kinds(string kind, string id, string? expected)
    {
        var view = new DockSurfaceView("rigging.wire", "Rigging", "https://ship.example.test", "/", 80, null, null, null, "surfaces")
        {
            Subjects = ["container", "project", "hostname"],
        };
        Assert.Equal(expected, DockSurfaces.Subject(view, kind, id));
        Assert.Null(DockSurfaces.Subject(view, "user", Guid));
    }

    private static DockManifest WithSurfaces(string surfaces) => DockManifest.Parse(
        FakeDockApp.DefaultManifest.Replace("\"theme\",", "\"theme\", \"surfaces\",", StringComparison.Ordinal).Replace("\"pairing\"", $"\"surfaces\":{surfaces},\"pairing\"", StringComparison.Ordinal), FakeDockApp.Origin, out _)!;

    [Theory]
    [InlineData("admin.group", "group", Guid, Guid)]
    [InlineData("admin.group", "group", "04030201-0605-0807-090A-0B0C0D0E0F10", null)]
    [InlineData("admin.group", "group", "00000000-0000-0000-0000-000000000000", null)]
    [InlineData("admin.group", "group", "Family", null)]
    [InlineData("admin.group", "user", Guid, null)]
    [InlineData("admin.user", "user", Guid, Guid)]
    [InlineData("admin.user", "group", Guid, null)]
    [InlineData("rigging.wire", "group", Guid, null)]
    public void People_and_groups_each_go_to_their_own_card_only(string surface, string kind, string id, string? expected)
    {
        var declared = Assert.Single(WithSurfaces($$$"""{"{{{surface}}}":{"path":"/card"}}""").Surfaces);
        var view = new DockSurfaceView(surface, "SHIP", FakeDockApp.Origin, "/", 80, null, null, null, "surfaces") { Subjects = declared.Subjects };

        Assert.Equal(expected, DockSurfaces.Subject(view, kind, id));
    }

    [Fact]
    public void A_group_kind_on_another_card_is_ignored() =>
        Assert.Empty(Assert.Single(WithSurfaces("""{"rigging.wire":{"path":"/wire","subjects":["group"]}}""").Surfaces).Subjects);

    [Fact]
    public void A_group_card_needs_approval_and_listing_its_own_kind_later_doesnt()
    {
        var none = WithSurfaces("{}");
        var card = WithSurfaces("""{"admin.group":{"path":"/card"}}""");
        var listed = WithSurfaces("""{"admin.group":{"path":"/card","subjects":["group"]}}""");

        Assert.Equal(["admin.group"], new DockUpdate(none, card).NewSurfaces);
        Assert.True(new DockUpdate(none, card).NeedsApproval);
        Assert.False(new DockUpdate(card, listed).NeedsApproval);
    }

    [Fact]
    public void A_card_the_app_already_offered_when_it_was_docked_is_named_until_its_allowed()
    {
        var manifest = WithSurfaces("""{"admin.user":{"path":"/user"},"admin.group":{"path":"/card"}}""");
        var dock = new DockApp { Origin = FakeDockApp.Origin, Grants = DockRules.Join(manifest.Capabilities), Surfaces = "admin.user" };

        Assert.Empty(new DockUpdate(manifest, manifest).NewSurfaces);
        Assert.Equal(["Group editor card"], DockUpdate.NotAllowed(dock, manifest, status: true));
        dock.Surfaces = "admin.user admin.group";
        Assert.Empty(DockUpdate.NotAllowed(dock, manifest, status: true));
    }

    [Fact]
    public void A_new_wiring_card_needs_approval()
    {
        var old = DockManifest.Parse(FakeDockApp.DefaultManifest, FakeDockApp.Origin, out _)!;
        var fresh = DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"pairing\"", "\"surfaces\":{\"rigging.wire\":{\"path\":\"/wire\",\"subjects\":[\"hostname\"]}},\"pairing\"", StringComparison.Ordinal), FakeDockApp.Origin, out _)!;
        Assert.Equal(["rigging.wire"], new DockUpdate(old, fresh).NewSurfaces);
    }

    [Fact]
    public void New_subject_kinds_need_approval_again()
    {
        var old = DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"pairing\"", "\"surfaces\":{\"rigging.wire\":{\"path\":\"/wire\",\"subjects\":[\"hostname\"]}},\"pairing\"", StringComparison.Ordinal), FakeDockApp.Origin, out _)!;
        var fresh = DockManifest.Parse(old.Json.Replace("\"hostname\"", "\"hostname\",\"container\"", StringComparison.Ordinal), FakeDockApp.Origin, out _)!;
        Assert.True(new DockUpdate(old, fresh).NeedsApproval);
    }
}
