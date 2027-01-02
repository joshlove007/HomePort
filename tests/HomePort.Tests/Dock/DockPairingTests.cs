using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Dock;

/// <summary>Pairing (protocol §10) end to end against the fake app: state, the intersection of grants and the framing proof.</summary>
public sealed class DockPairingTests : IClassFixture<DockPairingTests.Fixture>
{
    private static readonly Uri Host = new("https://homepage.example.test/");

    private readonly Fixture _fixture;

    public DockPairingTests(Fixture fixture)
    {
        _fixture = fixture;
        fixture.App.RootRedirects = 0;
        fixture.App.RedirectTarget = "/signin";
        fixture.App.CspOverride = null;
        fixture.App.RefusedPaths.Clear();
        while (fixture.App.FrameAncestors.TryTake(out _))
        {
        }

        // HomePort docks the fake app's origin once (protocol §10), so each test starts with nothing docked.
        fixture.Host.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(DockApps.Section, new DockApps(), CancellationToken.None))
            .GetAwaiter().GetResult();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Fixture : IAsyncDisposable
    {
        public FakeDockApp App { get; } = new();

        public HomePortFactory Host { get; }

        public Func<Task>? BeforeFrame { get; set; }

        public Fixture()
        {
            Host = new HomePortFactory
            {
                Settings = [("HomePort:PublicUrl", HostUrl)],
                TestServices = services => services.AddSingleton(new DockFetchSettings(TimeSpan.FromMinutes(5), (_, _) => new InterceptFrame(App.Handler, this))),
            };
        }

        private const string HostUrl = "https://homepage.example.test";

        private sealed class InterceptFrame(HttpMessageHandler inner, Fixture owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri?.AbsolutePath == "/" && owner.BeforeFrame is { } before)
                {
                    owner.BeforeFrame = null;
                    await before();
                }

                using var invoker = new HttpMessageInvoker(inner, disposeHandler: false);
                return await invoker.SendAsync(request, cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await App.DisposeAsync();
        }
    }

    /// <summary>A signed-in user of <paramref name="group"/> as the admin pages see them, with their live session.</summary>
    private async Task<CurrentUser> SignInAsync(int group = GroupLevels.Admin)
    {
        var user = await _fixture.Host.AddUserAsync("dock-" + Guid.NewGuid().ToString("N")[..8], group);
        using var client = await _fixture.Host.SignedInClientAsync(user);
        string? session = null;
        await _fixture.Host.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return new CurrentUser(user.Id, user.Username, group, session);
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _fixture.Host.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private static Tab Draft(string name) => new() { Name = name, Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User };

    private Task<DockManifest> ManifestAsync(CurrentUser admin) =>
        InScopeAsync(async services => (await DockConnect.FindAsync(services, admin, FakeDockApp.Origin, Host, Ct)).Value ?? throw new InvalidOperationException("No manifest"));

    private static DockRequest Everything(DockManifest manifest) => new(
        [.. DockGrants.Known(manifest.Capabilities, DockGrants.Capabilities)], manifest.Permissions, manifest.Sandbox, WeakerIsolationAccepted: false);

    /// <summary>Starts pairing and returns the approval page's address and its parameters.</summary>
    private async Task<(Uri Url, Dictionary<string, string> Query)> StartAsync(CurrentUser admin, DockManifest manifest, DockRequest request, Tab draft)
    {
        var (url, error) = await InScopeAsync(services => DockConnect.StartAsync(services, admin, Host, manifest, request, draft, Confirmed.Passed, Ct));
        Assert.True(url is not null, error);
        var uri = new Uri(url!);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        return (uri, query);
    }

    private Task<DockOutcome> FinishAsync(CurrentUser admin, string? state, string result, string capabilities, string? surfaces = null) =>
        InScopeAsync(services => DockConnect.FinishAsync(services, admin, state, result, capabilities, surfaces, Ct));

    private Task<(Tab? Tab, DockApp? Dock)> SavedAsync(string name) => InScopeAsync(async services =>
    {
        var db = services.GetRequiredService<HomePortDb>();
        var tab = await db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Name == name, Ct);
        return (tab, tab is null ? null : await DockApps.FindAsync(services.GetRequiredService<SettingsStore>(), tab.Id, Ct));
    });

    [Fact]
    public async Task Pairing_opens_the_apps_page_with_the_specs_parameters()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);

        var (url, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair params"));

        Assert.Equal("https://ship.example.test/connect/dock", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("1", query["dock"]);
        Assert.Equal("https://homepage.example.test", query["host_origin"]);
        Assert.Equal("https://homepage.example.test/admin/dock/return", query["return_uri"]);
        Assert.Equal("theme navigate sections badge search shortcuts", query["capabilities"]);
        Assert.Equal("clipboard-write", query["permissions"]);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", query["state"]);
    }

    [Fact]
    public async Task Surfaces_are_granted_one_by_one_and_only_where_their_page_allows_HomePort()
    {
        var admin = await SignInAsync();
        var original = _fixture.App.Manifest;
        try
        {
            _fixture.App.Manifest = original
                .Replace("\"telepathy\"]", "\"telepathy\", \"surfaces\"]", StringComparison.Ordinal)
                .Replace("\"pairing\"", "\"surfaces\": {\"account.security\": {\"path\": \"/dock/surface/security\", \"minHeight\": 160}, \"admin.user\": {\"path\": \"/dock/surface/user\"}}, \"pairing\"", StringComparison.Ordinal);
            var manifest = await ManifestAsync(admin);
            _fixture.App.RefusedPaths.Add("/dock/surface/user");
            var request = Everything(manifest) with { Surfaces = ["account.security", "admin.user", "account.profile"] };

            var (_, query) = await StartAsync(admin, manifest, request, Draft("Surfaced"));
            _fixture.App.FrameAncestors.Add("https://homepage.example.test");
            var outcome = await FinishAsync(admin, query["state"], "allowed", "theme surfaces", "account.security admin.user");

            Assert.Equal("account.security admin.user", query["surfaces"]);
            Assert.True(outcome.Succeeded, outcome.Message);
            Assert.Contains("User editor card", outcome.Message, StringComparison.Ordinal);
            var dock = (await SavedAsync("Surfaced")).Dock!;
            Assert.Equal("theme surfaces", dock.Grants);
            Assert.Equal("account.security", dock.Surfaces);
        }
        finally
        {
            _fixture.App.Manifest = original;
        }
    }

    [Fact]
    public async Task An_allowed_return_without_surfaces_grants_none()
    {
        var admin = await SignInAsync();
        var original = _fixture.App.Manifest;
        try
        {
            _fixture.App.Manifest = original
                .Replace("\"telepathy\"]", "\"telepathy\", \"surfaces\"]", StringComparison.Ordinal)
                .Replace("\"pairing\"", "\"surfaces\": {\"account.security\": {\"path\": \"/dock/surface/security\"}}, \"pairing\"", StringComparison.Ordinal);
            var manifest = await ManifestAsync(admin);
            var (_, query) = await StartAsync(admin, manifest, Everything(manifest) with { Surfaces = ["account.security"] }, Draft("No surfaces"));
            _fixture.App.FrameAncestors.Add("https://homepage.example.test");

            Assert.True((await FinishAsync(admin, query["state"], "allowed", "theme surfaces")).Succeeded);
            var dock = (await SavedAsync("No surfaces")).Dock!;
            Assert.Equal("theme", dock.Grants);
            Assert.Equal(string.Empty, dock.Surfaces);
        }
        finally
        {
            _fixture.App.Manifest = original;
        }
    }

    [Fact]
    public async Task Every_new_connection_asks_the_admin_to_confirm_before_the_app_is_asked()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        Task<(string? Url, string? Error)> Start() =>
            InScopeAsync(services => DockConnect.StartAsync(services, admin, Host, manifest, Everything(manifest), Draft("Asked"), new HomePort.Web.Auth.Confirmation(null), Ct));
        Task<DockOutcome> Connect() =>
            InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Asked"), new HomePort.Web.Auth.Confirmation(null), Ct));

        Assert.Null((await Start()).Url);
        Assert.False((await Connect()).Succeeded);
        Assert.Null((await SavedAsync("Asked")).Tab);

        // Confirmed once, for the setting's hours.
        await Confirmed.ForHoursAsync(_fixture.Host.Services, admin, Ct);
        Assert.NotNull((await Start()).Url);
        var connected = await Connect();
        Assert.True(connected.Succeeded, connected.Message);

        // Newer files at the same address don't ask, another page there does.
        await Confirmed.HoursAreOverAsync(_fixture.Host.Services, admin.Id!.Value, Ct);
        Task<HomePort.Web.Admin.AdminError?> Use(string json) => InScopeAsync(services => DockConnect.UseManifestAsync(
            services, admin, connected.TabId!.Value, DockManifest.Parse(json, FakeDockApp.Origin, out _)!, Host, new HomePort.Web.Auth.Confirmation(null), Ct));
        var changed = System.Text.Json.Nodes.JsonNode.Parse(manifest.Json)!.AsObject();
        changed["version"] = "99.1";
        Assert.Null(await Use(changed.ToJsonString()));
        changed["embed"] = new System.Text.Json.Nodes.JsonObject { ["url"] = "/elsewhere" };
        Assert.Equal("stepup.needs-2fa", (await Use(changed.ToJsonString()))?.Code);
        Assert.Equal(manifest.EmbedUrl, (await SavedAsync("Asked")).Tab!.Url);
    }

    /// <summary>A link that comes with a new card waits with it (protocol 1.8 §11.5); one that comes alone doesn't.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_link_waits_when_the_same_update_brings_a_new_card(bool withCard)
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var name = "Links " + withCard;
        var docked = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft(name), Confirmed.Passed, Ct));
        Assert.True(docked.Succeeded, docked.Message);
        var newer = System.Text.Json.Nodes.JsonNode.Parse(manifest.Json)!.AsObject();
        newer["manage"] = System.Text.Json.Nodes.JsonNode.Parse("""{"group":"/admin/objects/{id}"}""");
        if (withCard)
        {
            newer["surfaces"] = System.Text.Json.Nodes.JsonNode.Parse("""{"admin.group":{"path":"/card"}}""");
        }

        var error = await InScopeAsync(services => DockConnect.UseManifestAsync(services, admin, docked.TabId!.Value, DockManifest.Parse(newer.ToJsonString(), FakeDockApp.Origin, out _)!, Host, Confirmed.Passed, Ct));

        Assert.Equal(withCard, error is not null);
        var kept = DockManifest.FromSnapshot((await SavedAsync(name)).Dock!.Manifest, FakeDockApp.Origin)!;
        Assert.Equal(withCard ? null : "/admin/objects/{id}", kept.Manage.Group);
    }

    [Fact]
    public async Task An_app_is_docked_in_one_tab_only()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        Assert.True((await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Once"), Confirmed.Passed, Ct))).Succeeded);

        var again = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Twice"), Confirmed.Passed, Ct));
        var (url, error) = await InScopeAsync(services => DockConnect.StartAsync(services, admin, Host, manifest, Everything(manifest), Draft("Twice"), Confirmed.Passed, Ct));

        Assert.False(again.Succeeded);
        Assert.Contains("already docked as the tab Once", again.Message, StringComparison.Ordinal);
        Assert.Null(url);
        Assert.Contains("already docked", error, StringComparison.Ordinal);
        Assert.Null((await SavedAsync("Twice")).Tab);
    }

    /// <summary>Saved by both ways a newer manifest comes in: "Approve again" and "Use the new manifest" (protocol 1.8.1 §11.5).</summary>
    [Fact]
    public async Task A_link_waits_for_its_card_through_every_way_a_manifest_is_taken()
    {
        var admin = await SignInAsync();
        var original = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        DockManifest With(string group, string version)
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(original.Json)!.AsObject();
            json["version"] = version;
            json["capabilities"]!.AsArray().Add("surfaces");
            json["manage"] = new System.Text.Json.Nodes.JsonObject { ["user"] = "/people/{id}", ["group"] = group };
            json["surfaces"] = System.Text.Json.Nodes.JsonNode.Parse("""{"admin.user":{"path":"/dock/surface/user"},"admin.group":{"path":"/dock/surface/group"}}""");
            return DockManifest.Parse(json.ToJsonString(), FakeDockApp.Origin, out var errors) ?? throw new InvalidOperationException(string.Join(" ", errors));
        }

        var tabId = 0;
        async Task<string> ApproveAsync(DockManifest manifest, params string[] cards)
        {
            var draft = Draft("Held links");
            draft.Id = tabId;
            var outcome = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest) with { Surfaces = cards }, draft, Confirmed.Passed, Ct));
            Assert.True(outcome.Succeeded, outcome.Message);
            tabId = outcome.TabId!.Value;
            return outcome.Message;
        }

        async Task<(string, string?, string?)> SavedLinksAsync()
        {
            var dock = (await SavedAsync("Held links")).Dock!;
            var shown = DockHeldLinks.Shown(dock, DockManifest.FromSnapshot(dock.Manifest, dock.Origin)!);
            return (dock.HeldLinks, shown.User, shown.Group);
        }

        await ApproveAsync(original);
        await ApproveAsync(With("/groups/{id}", "2"), "admin.user");
        Assert.Equal(("admin.group", "/people/{id}", null), await SavedLinksAsync());

        Assert.Null(await InScopeAsync(services => DockConnect.UseManifestAsync(services, admin, tabId, With("/moved/{id}", "3"), Host, Confirmed.Passed, Ct)));
        Assert.Equal(("admin.group", "/people/{id}", null), await SavedLinksAsync());

        // Ticked, but its page doesn't let HomePort show it.
        _fixture.App.RefusedPaths.Add("/dock/surface/group");
        Assert.EndsWith("left out: Group editor card. The new link to a group's page waits with its card.", await ApproveAsync(With("/moved/{id}", "3"), "admin.user", "admin.group"), StringComparison.Ordinal);
        Assert.Equal(("admin.group", "/people/{id}", null), await SavedLinksAsync());

        _fixture.App.RefusedPaths.Clear();
        await ApproveAsync(With("/moved/{id}", "3"), "admin.user", "admin.group");
        Assert.Equal(("", "/people/{id}", "/moved/{id}"), await SavedLinksAsync());

        await ApproveAsync(With("/moved/{id}", "3"), "admin.user");
        Assert.Equal(("", "/people/{id}", "/moved/{id}"), await SavedLinksAsync());

        // Back to the version without links, and forward again with the cards left out.
        // Another admin: one may only check so many pages a minute.
        admin = await SignInAsync();
        Assert.Null(await InScopeAsync(services => DockConnect.UseManifestAsync(services, admin, tabId, original, Host, Confirmed.Passed, Ct)));
        Assert.Equal(("", null, null), await SavedLinksAsync());
        await ApproveAsync(With("/groups/{id}", "4"));
        Assert.Equal(("", "/people/{id}", "/groups/{id}"), await SavedLinksAsync());
    }

    [Fact]
    public async Task Docking_an_app_in_a_new_tab_retires_a_dormant_pairing_for_it()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var dormant = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Dormant"), Confirmed.Passed, Ct))).TabId!.Value;
        await _fixture.Host.UpdateAsync(async db =>
        {
            (await db.Tabs.FindAsync([dormant], Ct))!.Type = TabType.NewWindow;
            await db.SaveChangesAsync(Ct);
        });

        Assert.True((await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Successor"), Confirmed.Passed, Ct))).Succeeded);

        Assert.Null((await SavedAsync("Dormant")).Dock);
        Assert.NotNull((await SavedAsync("Successor")).Dock);
    }

    [Fact]
    public async Task Pairing_a_docked_tab_again_replaces_its_grants_only_once_approved()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var first = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest,
            Everything(manifest) with { Capabilities = ["theme"] }, Draft("Again"), Confirmed.Passed, Ct));
        var tab = (await SavedAsync("Again")).Tab!;

        var (_, denied) = await StartAsync(admin, manifest, Everything(manifest), tab);
        await FinishAsync(admin, denied["state"], "denied", "theme navigate");
        var kept = (await SavedAsync("Again")).Dock!.Grants;
        var (_, allowed) = await StartAsync(admin, manifest, Everything(manifest), tab);
        var outcome = await FinishAsync(admin, allowed["state"], "allowed", "theme navigate sections");

        Assert.Equal("theme", kept);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(first.TabId, outcome.TabId);
        Assert.Equal("theme navigate sections", (await SavedAsync("Again")).Dock!.Grants);
    }

    /// <summary>After docked apps that couldn't be read there's one way back: the pairing of the first time, with every check of it.</summary>
    [Fact]
    public async Task After_a_repair_an_app_pairs_again_as_it_did_the_first_time()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Repaired"), Confirmed.Passed, Ct));
        var tab = (await SavedAsync("Repaired")).Tab!;
        await _fixture.Host.UpdateAsync(async db =>
        {
            var row = await db.Settings.SingleAsync(s => s.Name == DockApps.Section, Ct);
            var stored = System.Text.Json.Nodes.JsonNode.Parse(row.Json)!;
            stored["apps"]![$"{tab.Id}"]!["grants"] = 7;
            row.Json = stored.ToJsonString();
            await db.SaveChangesAsync(Ct);
        });

        // Not before the repair, by either way.
        var (early, refused) = await InScopeAsync(services => DockConnect.StartAsync(services, admin, Host, manifest, Everything(manifest), tab, Confirmed.Passed, Ct));
        Assert.Equal((null, DockApps.CantBeRead), (early, refused));
        Assert.False((await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), tab, Confirmed.Passed, Ct))).Succeeded);
        Assert.Null(await InScopeAsync(services => AdminWrite.RunAsync(services.GetRequiredService<HomePortDb>(), () => SettingsRepair.SetUpAgainAsync<DockApps>(
            AdminCall.ForPage(services, admin) with { Confirmation = Confirmed.Passed }, DockApps.Section, ConfirmGroup.Apps, Ct), Ct)));
        Assert.Null((await SavedAsync("Repaired")).Dock);
        Assert.Equal("Fake SHIP", await WaitsAsync());

        // The app's own approval, and the check that it lets HomePort show it: without either it isn't docked.
        while (_fixture.App.FrameAncestors.TryTake(out _))
        {
        }

        var (url, query) = await StartAsync(admin, manifest, Everything(manifest), tab);
        Assert.Equal(FakeDockApp.Origin + "/connect/dock", url.GetLeftPart(UriPartial.Path));
        Assert.False((await FinishAsync(admin, "made-up", "allowed", "theme")).Succeeded);
        Assert.False((await FinishAsync(admin, query["state"], "allowed", "theme")).Succeeded);
        Assert.Null((await SavedAsync("Repaired")).Dock);
        Assert.NotNull(await WaitsAsync());

        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var outcome = await FinishAsync(admin, query["state"], "allowed", "theme");
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(("theme", ""), ((await SavedAsync("Repaired")).Dock!.Grants, (await SavedAsync("Repaired")).Dock!.Surfaces));
        Assert.Null(await WaitsAsync());

        Task<string?> WaitsAsync() => InScopeAsync(async services =>
            (await DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), Ct)).PairAgain.GetValueOrDefault(tab.Id)?.Name);
    }

    [Fact]
    public async Task A_manifest_from_another_app_on_the_same_origin_is_never_taken_as_an_update()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Same app"), Confirmed.Passed, Ct))).TabId!.Value;
        var other = DockManifest.Parse(manifest.Json.Replace(manifest.Id, "other.app", StringComparison.Ordinal), manifest.Origin, out _)!;

        var update = await InScopeAsync(services => DockConnect.UseManifestAsync(services, admin, tabId, other, Host, Confirmed.Passed, Ct));
        var tab = (await SavedAsync("Same app")).Tab!;
        var (url, error) = await InScopeAsync(services => DockConnect.StartAsync(services, admin, Host, other, Everything(other), tab, Confirmed.Passed, Ct));

        Assert.Contains("another app", update!.Message, StringComparison.Ordinal);
        Assert.Null(url);
        Assert.Contains("another app", error, StringComparison.Ordinal);
        Assert.Equal(manifest.Id, DockManifest.FromSnapshot((await SavedAsync("Same app")).Dock!.Manifest, manifest.Origin)!.Id);
    }

    [Fact]
    public async Task Finishing_grants_only_what_both_sides_approved_once_framing_is_allowed()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var request = Everything(manifest) with { Capabilities = ["theme", "navigate", "sections"] };
        var (_, query) = await StartAsync(admin, manifest, request, Draft("Pair ok"));
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");

        // A forged return can only narrow: "search" wasn't asked for, "telepathy" isn't a thing.
        var outcome = await FinishAsync(admin, query["state"], "allowed", "theme sections search telepathy");

        Assert.True(outcome.Succeeded, outcome.Message);
        var (tab, dock) = await SavedAsync("Pair ok");
        Assert.Equal(TabType.Iframe, tab!.Type);
        Assert.Equal("https://ship.example.test/", tab.Url);
        Assert.Equal("theme sections", dock!.Grants);
        Assert.Equal("clipboard-write", dock.Permissions);
        Assert.Equal("allow-downloads", dock.Sandbox);
        Assert.Equal(FakeDockApp.Origin, dock.Origin);
        Assert.False(dock.Manual);
        Assert.Equal(manifest.Json, dock.Manifest);
        Assert.Equal("https://ship.example.test/", dock.ManifestBase);
    }

    [Fact]
    public async Task State_is_used_once()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair once"));
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");

        Assert.True((await FinishAsync(admin, query["state"], "allowed", "theme")).Succeeded);
        Assert.False((await FinishAsync(admin, query["state"], "allowed", "theme")).Succeeded);
    }

    [Fact]
    public async Task A_finish_that_fails_can_be_tried_again_on_the_same_pairing()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair again"));

        // More often than address checks are allowed in a minute: finishing isn't one of them.
        for (var i = 0; i < HomePort.Web.Tabs.FrameCheckGate.ChecksPerMinute + 2; i++)
        {
            var failed = await FinishAsync(admin, query["state"], "allowed", "theme");
            Assert.True(failed.CanRetry);
            Assert.Contains("frame-ancestors", failed.Message, StringComparison.Ordinal);
        }

        Assert.Null((await SavedAsync("Pair again")).Tab);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var outcome = await FinishAsync(admin, query["state"], "allowed", "theme");

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal("theme", (await SavedAsync("Pair again")).Dock!.Grants);
        var used = await FinishAsync(admin, query["state"], "allowed", "theme navigate");
        Assert.False(used.Succeeded || used.CanRetry);
        Assert.Contains("already used", used.Message, StringComparison.Ordinal);
        Assert.Equal("theme", (await SavedAsync("Pair again")).Dock!.Grants);
        // Nor do they use up the checks: looking at the address still works.
        Assert.NotNull(await ManifestAsync(admin));
    }

    [Fact]
    public void An_app_that_is_down_at_Finish_is_not_sent_back_to_pairing()
    {
        using var down = new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway);
        down.Headers.Add("X-Frame-Options", "DENY");

        var answer = DockFetch.Judge(down, new Uri(FakeDockApp.Origin), Host);

        Assert.Equal("ship.example.test isn't answering right now (error 502). Try again in a moment.", answer.Error);
        Assert.False(answer.Refused);
    }

    [Fact]
    public async Task A_gate_that_changed_during_pairing_leads_back_to_the_tab()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        // Paired as gated, and no gate serves it now.
        var state = _fixture.Host.Services.GetRequiredService<DockPairing>().Start(admin, Host, manifest, Everything(manifest) with { Gated = true, GatedAcknowledged = true }, Draft("Gate gone"));

        var outcome = await InScopeAsync(services => DockConnect.FinishAsync(services, admin, state, "allowed", "theme", null, Ct, gated: "1"));

        Assert.Contains("paired again", outcome.Message, StringComparison.Ordinal);
        Assert.False(outcome.CanRetry);
        var pairing = _fixture.Host.Services.GetRequiredService<DockPairing>();
        Assert.Equal(DockTurn.Over, pairing.Look(state, admin).Turn);
        Assert.True(pairing.GiveUp(state, admin, keep: true));
    }

    [Fact]
    public async Task An_app_that_got_behind_the_gate_during_pairing_leads_back_to_the_tab_too()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var pairing = _fixture.Host.Services.GetRequiredService<DockPairing>();
        var state = pairing.Start(admin, Host, manifest, Everything(manifest), Draft("Gate new"));
        var gated = new GatedApp { Host = new Uri(FakeDockApp.Origin).Host, BackendUrl = "http://192.168.1.20:8080" };
        await SetGateAsync(db => db.GatedApps.Add(gated), on: true);
        try
        {
            var outcome = await InScopeAsync(services => DockConnect.FinishAsync(services, admin, state, "allowed", "theme", null, Ct));

            Assert.False(outcome.Succeeded);
            Assert.Contains("paired again", outcome.Message, StringComparison.Ordinal);
            Assert.False(outcome.CanRetry);
            Assert.Equal(DockTurn.Over, pairing.Look(state, admin).Turn);
            Assert.Null((await SavedAsync("Gate new")).Tab);
        }
        finally
        {
            await SetGateAsync(db => db.GatedApps.Remove(gated), on: false);
        }
    }

    private async Task SetGateAsync(Action<HomePortDb> change, bool on)
    {
        await _fixture.Host.UpdateAsync(async db =>
        {
            change(db);
            await db.SaveChangesAsync(Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(HomePort.Web.Gate.GateSettings.Section, new HomePort.Web.Gate.GateSettings { ProxyEnabled = on }, Ct);
        });
        await _fixture.Host.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>().ReloadAsync(Ct);
    }

    [Fact]
    public async Task Of_two_clicks_or_tabs_only_one_finishes()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair twice"));
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        DockOutcome? second = null;
        _fixture.BeforeFrame = async () => second = await FinishAsync(admin, query["state"], "allowed", "theme");

        var first = await FinishAsync(admin, query["state"], "allowed", "theme");

        Assert.True(first.Succeeded, first.Message);
        Assert.False(second!.Succeeded);
        Assert.Contains("already finishing", second.Message, StringComparison.Ordinal);
        Assert.False((await FinishAsync(admin, query["state"], "allowed", "theme")).Succeeded);
        Assert.Equal(1, await InScopeAsync(services => services.GetRequiredService<HomePortDb>().Tabs.CountAsync(t => t.Name == "Pair twice", Ct)));
    }

    [Fact]
    public async Task An_app_that_answers_after_the_time_limit_is_docked_by_the_next_try()
    {
        await using var app = new FakeDockApp();
        var slow = new SlowOnce(app.Handler);
        await using var host = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://homepage.example.test")],
            TestServices = services => services.AddSingleton(new DockFetchSettings(TimeSpan.FromSeconds(2), (_, _) => new KeptHandler(slow))),
        };
        var user = await host.AddUserAsync("dock-late", GroupLevels.Admin);
        using var client = await host.SignedInClientAsync(user);
        string? session = null;
        await host.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        var admin = new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session);
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest, FakeDockApp.Origin, out _)!;
        app.FrameAncestors.Add("https://homepage.example.test");
        await using var scope = host.Services.CreateAsyncScope();
        var (url, error) = await DockConnect.StartAsync(scope.ServiceProvider, admin, Host, manifest, Everything(manifest), Draft("Late"), Confirmed.Passed, Ct);
        Assert.True(url is not null, error);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url!).Query)["state"].ToString();

        slow.Late = true;
        var late = await DockConnect.FinishAsync(scope.ServiceProvider, admin, state, "allowed", "theme", null, Ct);
        await slow.Answered.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var tabs = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Tabs.CountAsync(t => t.Name == "Late", Ct);
        var again = await DockConnect.FinishAsync(scope.ServiceProvider, admin, state, "allowed", "theme", null, Ct);

        Assert.Equal("The app didn't answer in time.", late.Message);
        Assert.True(late.CanRetry);
        // Its answer came after all, but nobody was waiting for it any more.
        Assert.Equal(0, tabs);
        Assert.True(again.Succeeded, again.Message);
    }

    /// <summary>Answers one request only after whoever asked gave up.</summary>
    private sealed class SlowOnce(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(inner, disposeHandler: false);

        public bool Late { get; set; }

        public TaskCompletionSource Answered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Late)
            {
                Late = false;
                var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var registration = cancellationToken.Register(givenUp.SetResult);
                await givenUp.Task;
                Answered.SetResult();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return await _invoker.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task After_cancelling_in_the_app_the_editor_gets_back_what_was_filled_in()
    {
        var user = await _fixture.Host.AddUserAsync("dock-back-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin);
        using var client = await _fixture.Host.SignedInClientAsync(user);
        string? session = null;
        await _fixture.Host.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        var admin = new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session);
        var manifest = await ManifestAsync(admin);
        var draft = Draft("Pair cancelled");
        draft.Url = "https://ship.example.test";
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest) with { Capabilities = ["theme"] }, draft);

        var html = await client.GetStringAsync(new Uri($"/admin/dock/return?state={query["state"]}&result=denied", UriKind.Relative), Ct);
        var pairing = _fixture.Host.Services.GetRequiredService<DockPairing>();

        Assert.Contains("Docking was cancelled on Fake SHIP&#x27;s page.", html, StringComparison.Ordinal);
        Assert.Contains("Back to the tab", html, StringComparison.Ordinal);
        Assert.True(pairing.GiveUp(query["state"], admin, keep: true));
        Assert.False((await FinishAsync(admin, query["state"], "allowed", "theme")).Succeeded);
        var back = pairing.TakeReturning(admin)!;
        Assert.Equal(("Pair cancelled", "https://ship.example.test"), (back.Draft.Name, back.Draft.Url));
        Assert.Equal(["theme"], back.Request.Capabilities);
    }

    [Theory]
    [InlineData(404, "text/html", "", nameof(DockMiss.NoManifest))]
    [InlineData(200, "text/html", "<html>", nameof(DockMiss.NoManifest))]
    [InlineData(502, "text/html", "", nameof(DockMiss.Unreachable))]
    [InlineData(200, "application/json", "{}", nameof(DockMiss.Broken))]
    [InlineData(0, "", "", nameof(DockMiss.Unreachable))]
    public async Task A_look_tells_an_app_that_cant_dock_from_one_that_doesnt_answer(int status, string type, string body, string expected)
    {
        var fetch = new DockFetch(new DockFetchSettings(TimeSpan.FromMinutes(1), (_, _) => new Fixed(status, type, body)), Microsoft.Extensions.Logging.Abstractions.NullLogger<DockFetch>.Instance);

        var found = await fetch.ManifestAsync(new Uri("https://app.example.test/"), Host, Ct);

        Assert.Null(found.Value);
        Assert.Equal(expected, found.Miss.ToString());
    }

    private sealed class Fixed(int status, string type, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => status == 0
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection refused"))
            : Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) });
    }

    [Fact]
    public async Task State_only_works_for_the_admin_and_session_that_started_it()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair bound"));
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var otherAdmin = await SignInAsync();
        var sameUserOtherSession = admin with { SessionId = otherAdmin.SessionId };

        Assert.False((await FinishAsync(otherAdmin, query["state"], "allowed", "theme")).Succeeded);
        Assert.False((await FinishAsync(sameUserOtherSession, query["state"], "allowed", "theme")).Succeeded);
        Assert.False((await FinishAsync(admin, query["state"] + "x", "allowed", "theme")).Succeeded);
        Assert.True((await FinishAsync(admin, query["state"], "allowed", "theme")).Succeeded);
    }

    [Fact]
    public async Task Nothing_is_saved_when_the_app_doesnt_allow_HomePort_yet()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair unproven"));

        var outcome = await FinishAsync(admin, query["state"], "allowed", "theme");

        Assert.False(outcome.Succeeded);
        Assert.Contains("frame-ancestors", outcome.Message, StringComparison.Ordinal);
        Assert.Null((await SavedAsync("Pair unproven")).Tab);
    }

    [Fact]
    public async Task A_denial_changes_nothing()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair denied"));
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");

        Assert.False((await FinishAsync(admin, query["state"], "denied", "theme")).Succeeded);
        Assert.Null((await SavedAsync("Pair denied")).Tab);
    }

    [Fact]
    public async Task The_apps_approval_page_sends_the_admin_back_with_a_303()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), Draft("Pair page"));
        using var app = new HttpClient(new KeptHandler(_fixture.App.Handler)) { BaseAddress = new Uri(FakeDockApp.Origin) };

        using var approve = await app.PostAsync(new Uri("/connect/dock", UriKind.Relative), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["return_uri"] = query["return_uri"],
            ["state"] = query["state"],
            ["host_origin"] = query["host_origin"],
            ["capabilities"] = "theme navigate",
        }), Ct);

        Assert.Equal(System.Net.HttpStatusCode.SeeOther, approve.StatusCode);
        var back = approve.Headers.Location!;
        Assert.StartsWith("https://homepage.example.test/admin/dock/return?", back.AbsoluteUri, StringComparison.Ordinal);
        var returned = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(back.Query);
        Assert.True((await FinishAsync(admin, returned["state"], returned["result"]!, returned["capabilities"]!)).Succeeded);
        Assert.Equal("theme navigate", (await SavedAsync("Pair page")).Dock!.Grants);
    }

    [Fact]
    public async Task Opening_the_return_page_changes_nothing()
    {
        var user = await _fixture.Host.AddUserAsync("dock-get-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin);
        using var client = await _fixture.Host.SignedInClientAsync(user);

        using var page = await client.GetAsync(new Uri("/admin/dock/return?state=whatever&result=allowed&capabilities=theme", UriKind.Relative), Ct);

        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("expired", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pairing_by_hand_still_needs_the_framing_proof()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);

        var refused = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("By hand"), Confirmed.Passed, Ct));
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var allowed = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("By hand"), Confirmed.Passed, Ct));

        Assert.False(refused.Succeeded);
        Assert.True(allowed.Succeeded, allowed.Message);
        Assert.True((await SavedAsync("By hand")).Dock!.Manual);
    }

    [Fact]
    public async Task Only_admins_dock_apps()
    {
        var coAdmin = await SignInAsync(GroupLevels.CoAdmin);

        var found = await InScopeAsync(services => DockConnect.FindAsync(services, coAdmin, FakeDockApp.Origin, Host, Ct));

        Assert.Null(found.Value);
        Assert.Equal(DockConnect.AdminsOnly.Message, found.Error);
    }

    [Theory]
    [InlineData("https://homepage.example.test/")]
    [InlineData("https://homepage.example.test/ship/")]
    [InlineData("https://homepage.example.test:8443/")]
    [InlineData("https://HOMEPAGE.example.test./")]
    public async Task HomePorts_own_origin_is_never_docked(string address)
    {
        var admin = await SignInAsync();

        var found = await InScopeAsync(services => DockConnect.FindAsync(services, admin, address, Host, Ct));

        Assert.Null(found.Value);
        Assert.Contains("HomePort's own address", found.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_configured_but_inactive_gate_does_not_make_an_app_gated()
    {
        var admin = await SignInAsync();
        await _fixture.Host.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "gated.example.test", BackendUrl = "http://10.0.0.9" });
            await db.SaveChangesAsync(Ct);
        });

        var found = await InScopeAsync(services => DockConnect.FindAsync(services, admin, "https://gated.example.test/", Host, Ct));
        var dotted = await InScopeAsync(services => DockConnect.FindAsync(services, admin, "https://gated.example.test./", Host, Ct));

        Assert.NotNull(found.Value);
        Assert.NotNull(dotted.Value);
        Assert.Equal("https://gated.example.test", found.Value.Origin);
        Assert.Equal("https://gated.example.test.", dotted.Value.Origin);
    }

    [Fact]
    public async Task A_new_embed_page_from_an_update_needs_its_own_framing_proof()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Moved embed"), Confirmed.Passed, Ct))).TabId!.Value;
        var original = _fixture.App.Manifest;
        try
        {
            _fixture.App.Manifest = original.Replace("\"url\": \"/\"", "\"url\": \"/signin\"", StringComparison.Ordinal);
            var fresh = await ManifestAsync(admin);
            while (_fixture.App.FrameAncestors.TryTake(out _))
            {
            }

            var refused = await InScopeAsync(services => DockConnect.UseManifestAsync(services, admin, tabId, fresh, Host, Confirmed.Passed, Ct));
            Assert.NotNull(refused);
            Assert.Equal("https://ship.example.test/", (await SavedAsync("Moved embed")).Tab!.Url);

            _fixture.App.FrameAncestors.Add("https://homepage.example.test");
            Assert.Null(await InScopeAsync(services => DockConnect.UseManifestAsync(services, admin, tabId, fresh, Host, Confirmed.Passed, Ct)));
            Assert.Equal("https://ship.example.test/signin", (await SavedAsync("Moved embed")).Tab!.Url);
        }
        finally
        {
            _fixture.App.Manifest = original;
        }
    }

    [Fact]
    public async Task Undocking_keeps_the_tab()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var outcome = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Undock me"), Confirmed.Passed, Ct));

        Assert.Null(await InScopeAsync(services => DockConnect.UndockAsync(services, admin, outcome.TabId!.Value, Ct)));
        var (tab, dock) = await SavedAsync("Undock me");
        Assert.NotNull(tab);
        Assert.Null(dock);
    }

    [Fact]
    public async Task A_demotion_during_the_framing_probe_refuses_the_write()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        _fixture.BeforeFrame = () => _fixture.Host.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Ct));

        var outcome = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Demoted during docking"), Confirmed.Passed, Ct));

        Assert.False(outcome.Succeeded);
        Assert.Equal(DockConnect.AdminsOnly.Message, outcome.Message);
        Assert.Null((await SavedAsync("Demoted during docking")).Tab);
    }

    [Fact]
    public async Task Docking_a_managed_tab_removes_its_gate_route_and_handshake_codes()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tab = Draft("Managed docking");
        tab.Type = TabType.NewWindow;
        tab.SameWindow = true;
        tab.Url = "https://old.example.test/";
        var gated = new GatedApp { Host = "old.example.test", BackendUrl = "http://192.168.1.20:8080", Enabled = true };
        await _fixture.Host.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            gated.TabId = tab.Id;
            db.GatedApps.Add(gated);
            await db.SaveChangesAsync(Ct);
            db.GateHandshakeCodes.Add(new GateHandshakeCode { Id = "managed-dock-code", AppId = gated.Id, SessionId = admin.SessionId!, Expires = DateTime.UtcNow.AddMinutes(1) });
            await db.SaveChangesAsync(Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(HomePort.Web.Gate.GateSettings.Section, new HomePort.Web.Gate.GateSettings { ProxyEnabled = true }, Ct);
        });
        var config = _fixture.Host.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>();
        try
        {
            await config.ReloadAsync(Ct);
            Assert.NotNull(config.Match(new Microsoft.AspNetCore.Http.HostString(gated.Host)));

            var outcome = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), tab, Confirmed.Passed, Ct));

            Assert.True(outcome.Succeeded, outcome.Message);
            Assert.Null(config.Match(new Microsoft.AspNetCore.Http.HostString(gated.Host)));
            Assert.False(await _fixture.Host.QueryAsync(db => db.GatedApps.AnyAsync(a => a.Id == gated.Id, Ct)));
            Assert.False(await _fixture.Host.QueryAsync(db => db.GateHandshakeCodes.AnyAsync(c => c.Id == "managed-dock-code", Ct)));
            Assert.Equal(FakeDockApp.Origin + "/", (await SavedAsync(tab.Name)).Tab!.Url);
        }
        finally
        {
            await _fixture.Host.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(HomePort.Web.Gate.GateSettings.Section, new HomePort.Web.Gate.GateSettings(), Ct));
            await config.ReloadAsync(Ct);
        }
    }

    [Fact]
    public async Task Check_again_marks_the_tab_blocked_only_when_the_app_says_no()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Check again"), Confirmed.Passed, Ct))).TabId!.Value;
        while (_fixture.App.FrameAncestors.TryTake(out _))
        {
        }

        // An answer HomePort can't use (a redirect elsewhere) says nothing about browsers.
        _fixture.App.RootRedirects = 1;
        _fixture.App.RedirectTarget = "https://elsewhere.example.test/";
        Assert.False((await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct))).Succeeded);
        Assert.False(await BlockedAsync(tabId));

        // A bare page without framing headers (a proxy's error page while the app restarts) isn't a refusal either.
        _fixture.App.RootRedirects = 0;
        _fixture.App.CspOverride = string.Empty;
        Assert.False((await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct))).Succeeded);
        Assert.False(await BlockedAsync(tabId));

        _fixture.App.CspOverride = null;
        Assert.False((await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct))).Succeeded);
        Assert.True(await BlockedAsync(tabId));
        Assert.False((await SavedAsync("Check again")).Dock!.LastCheckAllowed);
    }

    [Fact]
    public async Task An_app_that_no_longer_knows_HomePort_says_so_to_whoever_sees_its_tab_and_pairing_again_ends_that()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Forgets"), Confirmed.Passed, Ct))).TabId!.Value;
        using var user = await _fixture.Host.SignedInClientAsync(await _fixture.Host.AddUserAsync("known-user", GroupLevels.User));
        using var guest = _fixture.Host.AnonymousClient();

        Assert.Equal("known", await KnownAsync(user, tabId));
        using var hidden = await guest.GetAsync(new Uri($"/api/dock/{tabId}/known", UriKind.Relative), Ct);
        Assert.False(hidden.IsSuccessStatusCode);

        while (_fixture.App.FrameAncestors.TryTake(out _))
        {
        }

        // A new check by an Admin: what was known before doesn't count any more.
        await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct));
        var asked = Framings();
        Assert.Equal("forgotten", await KnownAsync(user, tabId));
        Assert.Equal("forgotten", await KnownAsync(user, tabId));
        Assert.Equal(asked + 1, Framings());

        var (tab, before) = await SavedAsync("Forgets");
        var (_, query) = await StartAsync(admin, manifest, Everything(manifest), tab!);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        Assert.True((await FinishAsync(admin, query["state"], "allowed", before!.Grants, before.Surfaces)).Succeeded);

        Assert.Equal("known", await KnownAsync(user, tabId));
        Assert.Equal(tabId, (await SavedAsync("Forgets")).Tab!.Id);
    }

    [Fact]
    public async Task What_a_check_kept_about_a_forgotten_app_goes_when_the_app_knows_HomePort_again()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var draft = Draft("Comes back");
        draft.GroupId = GroupLevels.Guest;
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), draft, Confirmed.Passed, Ct))).TabId!.Value;
        while (_fixture.App.FrameAncestors.TryTake(out _))
        {
        }

        await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct));
        using var client = _fixture.Host.AnonymousClient();
        Assert.Contains("data-frame-hint=\"forgotten\"", await PaneAsync(), StringComparison.Ordinal);

        // What was kept counts for this tab, its address as it is, and the address HomePort was opened at. The tab editor asks the same.
        var (kept, left) = await SavedAsync("Comes back");
        var hints = await InScopeAsync(services => TabFrameHints.LoadAsync(services.GetRequiredService<SettingsStore>(), Ct));
        Assert.True(DockKnown.WasForgotten(hints, kept!, left!, Host));
        Assert.False(DockKnown.WasForgotten(hints, kept!, left!, new Uri("https://other.example.test")));
        Assert.False(DockKnown.WasForgotten(hints, new Tab { Name = "Comes back", Id = tabId, Url = "https://moved.example.test/" }, left!, Host));
        Assert.False(DockKnown.WasForgotten(hints, new Tab { Name = "Comes back", Id = tabId + 1000, Url = kept!.Url }, left!, Host));

        // Still forgotten: asking changes nothing.
        Assert.Equal("forgotten", await KnownAsync(client, tabId));
        Assert.Contains("data-frame-hint=\"forgotten\"", await PaneAsync(), StringComparison.Ordinal);

        // A check after that, so the answer above isn't the one kept for 30 seconds.
        await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct));

        // Another address the app allows doesn't undo what was found for this one.
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var (tab, dock) = await SavedAsync("Comes back");
        await InScopeAsync(async services =>
        {
            await DockKnown.ForgiveAsync(services, tab!, dock!, new Uri("https://other.example.test"), Ct);
            return true;
        });
        Assert.Contains("data-frame-hint=\"forgotten\"", await PaneAsync(), StringComparison.Ordinal);

        Assert.Equal("known", await KnownAsync(client, tabId));
        Assert.DoesNotContain("data-frame-hint", await PaneAsync(), StringComparison.Ordinal);
        Assert.False((await SavedAsync("Comes back")).Dock!.LastCheckLeftOut);
        Assert.True((await SavedAsync("Comes back")).Dock!.LastCheckAllowed);

        async Task<string> PaneAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Host, "/tab/Comes%20back"));
            using var page = await client.SendAsync(request, Ct);
            var html = await page.Content.ReadAsStringAsync(Ct);
            var pane = html[html.IndexOf("aria-label=\"Comes back\"", StringComparison.Ordinal)..];
            return pane[..pane.IndexOf('>', StringComparison.Ordinal)];
        }
    }

    [Fact]
    public async Task Another_address_of_HomePorts_or_many_askers_at_once_dont_ask_the_app_again()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Asked once"), Confirmed.Passed, Ct))).TabId!.Value;
        var app = (await SavedAsync("Asked once")).Dock!;
        var known = _fixture.Host.Services.GetRequiredService<DockKnown>();
        var asked = Framings();

        var together = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => known.CheckAsync(tabId, app, Host, Ct), Ct)));
        Assert.All(together, standing => Assert.Equal(DockStanding.Known, standing));
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(DockStanding.Unknown, await known.CheckAsync(tabId, app, new Uri($"https://other{i}.example.test"), Ct));
        }

        Assert.Equal(DockStanding.Known, await known.CheckAsync(tabId, app, Host, Ct));
        Assert.Equal(asked + 1, Framings());

        // Checked again by an Admin: that clears it, for any address.
        app.LastCheck = app.LastCheck!.Value.AddSeconds(1);
        Assert.Equal(DockStanding.Known, await known.CheckAsync(tabId, app, Host, Ct));
        Assert.Equal(asked + 2, Framings());
    }

    /// <summary>Somebody who waited while another asked the app gets that answer, although they came first.</summary>
    [Fact]
    public async Task Asking_just_before_somebody_elses_answer_is_kept_doesnt_ask_again()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Asked late"), Confirmed.Passed, Ct));
        var app = (await SavedAsync("Asked late")).Dock!;
        using var clock = new SlowFirstClock();
        var known = new DockKnown(_fixture.Host.Services.GetRequiredService<DockFetch>(), clock);
        var asked = Framings();

        var first = Task.Run(() => known.CheckAsync(1, app, Host, Ct), Ct);
        await clock.Read.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // Its own thread, to see that the second one either waits for the first or is through.
        Task<DockStanding>? second = null;
        var asking = new Thread(() => second = known.CheckAsync(1, app, Host, Ct)) { IsBackground = true };
        asking.Start();
        Assert.True(SpinWait.SpinUntil(() => !asking.IsAlive || asking.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(10)));
        clock.Go();
        Assert.True(asking.Join(TimeSpan.FromSeconds(10)));

        Assert.Equal([DockStanding.Known, DockStanding.Known], await Task.WhenAll(first, second!));
        Assert.Equal(asked + 1, Framings());
    }

    // The first time anybody reads it takes until Go; later ones are later.
    private sealed class SlowFirstClock : TimeProvider, IDisposable
    {
        private readonly TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _go = new();
        private int _reads;

        public Task Read => _read.Task;

        public void Go() => _go.Set();

        public void Dispose() => _go.Dispose();

        public override DateTimeOffset GetUtcNow()
        {
            var read = Interlocked.Increment(ref _reads);
            if (read == 1)
            {
                _read.SetResult();
                _go.Wait(TimeSpan.FromSeconds(10));
            }

            return new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(read);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task An_app_that_is_down_or_says_nothing_about_frames_isnt_said_to_have_forgotten_HomePort(string? policy)
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Down " + policy?.Length), Confirmed.Passed, Ct))).TabId!.Value;
        while (_fixture.App.FrameAncestors.TryTake(out _))
        {
        }

        if (policy is null)
        {
            _fixture.BeforeFrame = () => throw new HttpRequestException("down");
        }
        else
        {
            _fixture.App.CspOverride = policy;
        }

        using var user = await _fixture.Host.SignedInClientAsync(await _fixture.Host.AddUserAsync("down-user-" + policy?.Length, GroupLevels.User));
        Assert.Equal("unknown", await KnownAsync(user, tabId));
    }

    [Theory]
    [InlineData(200, null, null, "forgotten", true)]
    [InlineData(200, "", "DENY", "blocked", false)]
    [InlineData(403, null, null, null, false)]
    [InlineData(403, "", "DENY", null, false)]
    [InlineData(404, null, null, null, false)]
    [InlineData(502, null, null, null, false)]
    [InlineData(502, "", "DENY", null, false)]
    // A maintenance page in the app's place: no manifest either.
    [InlineData(200, null, null, "blocked", false, "text/html")]
    public async Task After_Check_again_only_an_app_that_leaves_HomePort_out_is_said_to_have_forgotten_it(int status, string? policy, string? options, string? hint, bool leftOut, string? manifestType = null)
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var name = $"Hint {status} {options}{manifestType?.Length}".Trim();
        // For everybody: the sign-in's cookie belongs to the test address, not to the one HomePort pairs with.
        var draft = Draft(name);
        draft.GroupId = GroupLevels.Guest;
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), draft, Confirmed.Passed, Ct))).TabId!.Value;
        while (_fixture.App.FrameAncestors.TryTake(out _))
        {
        }

        var json = _fixture.App.ManifestContentType;
        (_fixture.App.PageStatus, _fixture.App.CspOverride, _fixture.App.FrameOptions, _fixture.App.ManifestContentType) = (status, policy, options, manifestType ?? json);
        try
        {
            Assert.False((await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct))).Succeeded);
            using var client = _fixture.Host.AnonymousClient();
            Assert.Equal(leftOut ? "forgotten" : "unknown", await KnownAsync(client, tabId));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Host, $"/tab/{Uri.EscapeDataString(name)}"));
            using var page = await client.SendAsync(request, Ct);
            var html = await page.Content.ReadAsStringAsync(Ct);

            var pane = html[html.IndexOf($"aria-label=\"{name}\"", StringComparison.Ordinal)..];
            pane = pane[..pane.IndexOf('>', StringComparison.Ordinal)];
            Assert.Contains("data-dock-origin", pane, StringComparison.Ordinal);
            Assert.Equal(hint is not null, pane.Contains("data-frame-hint", StringComparison.Ordinal));
            Assert.Contains(hint is null ? string.Empty : $"data-frame-hint=\"{hint}\"", pane, StringComparison.Ordinal);
            Assert.Equal(leftOut, (await SavedAsync(name)).Dock!.LastCheckLeftOut);
        }
        finally
        {
            (_fixture.App.PageStatus, _fixture.App.CspOverride, _fixture.App.FrameOptions, _fixture.App.ManifestContentType) = (200, null, null, json);
        }
    }

    [Fact]
    public void Only_the_apps_own_page_counts_as_leaving_HomePort_out()
    {
        Assert.True(Leaves(HttpStatusCode.OK, "Content-Security-Policy", "frame-ancestors 'self'"));
        Assert.True(Leaves(HttpStatusCode.OK, "Content-Security-Policy", "frame-ancestors 'none'"));
        Assert.False(Leaves(HttpStatusCode.OK, "Content-Security-Policy", "frame-ancestors https://homepage.example.test"));
        Assert.False(Leaves(HttpStatusCode.Forbidden, "X-Frame-Options", "DENY"));
        Assert.False(Leaves(HttpStatusCode.NotFound, "Content-Security-Policy", "frame-ancestors 'self'"));
        Assert.False(Leaves(HttpStatusCode.BadGateway, "Content-Security-Policy", "frame-ancestors 'self'"));

        static bool Leaves(HttpStatusCode status, string header, string value)
        {
            using var page = new HttpResponseMessage(status);
            page.Headers.TryAddWithoutValidation(header, value);
            return DockFetch.Judge(page, new Uri(FakeDockApp.Origin), Host).LeavesHostOut;
        }
    }

    [Theory]
    [InlineData(GroupLevels.Admin, true)]
    [InlineData(GroupLevels.CoAdmin, false)]
    [InlineData(GroupLevels.User, false)]
    public async Task Only_Admins_get_Pair_again_in_the_tab(int group, bool button)
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var name = $"Offer {group}";
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft(name), Confirmed.Passed, Ct))).TabId!.Value;
        using var client = await _fixture.Host.SignedInClientAsync(await _fixture.Host.AddUserAsync("offer-" + group, group));

        var html = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri($"/tab/{Uri.EscapeDataString(name)}", UriKind.Relative), Ct));

        Assert.Equal(button, html.Contains($"/admin/tabs?edit={tabId}&pair=again", StringComparison.Ordinal));
        Assert.Equal(!button, html.Contains($"An Admin has to connect {name} to HomePort again.", StringComparison.Ordinal));
    }

    [Fact]
    public void The_question_before_undocking_names_only_what_goes()
    {
        var all = DockUndock.Question("SHIP", new DockApp { Grants = "theme sections search changes surfaces", Surfaces = "account.profile admin.user" }, followed: true, isShip: true);
        Assert.Collection(all.Points,
            cards => Assert.Equal("SHIP's cards disappear from everybody's Account page and Admin > Users.", cards),
            bar => Assert.Equal("SHIP loses its sections in the top bar and its results in search.", bar),
            people => Assert.StartsWith("HomePort still takes its people from SHIP", people, StringComparison.Ordinal));
        Assert.Contains("Settings, Docking", all.Afterwards, StringComparison.Ordinal);

        var plain = DockUndock.Question("Wiki", new DockApp { Grants = "theme" }, followed: false, isShip: false);
        Assert.Empty(plain.Points);
        Assert.DoesNotContain("SHIP", plain.Afterwards, StringComparison.Ordinal);
    }

    private int Framings() => _fixture.App.Requests.Count(r => r.FetchDest == "iframe");

    private static async Task<string?> KnownAsync(HttpClient client, int tabId)
    {
        using var answer = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync(new Uri($"/api/dock/{tabId}/known", UriKind.Relative), Ct));
        return answer.RootElement.GetProperty("state").GetString();
    }

    [Fact]
    public async Task Check_again_refuses_an_app_HomePorts_gate_now_serves()
    {
        var admin = await SignInAsync();
        var manifest = await ManifestAsync(admin);
        _fixture.App.FrameAncestors.Add("https://homepage.example.test");
        var tabId = (await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, Everything(manifest), Draft("Gated later"), Confirmed.Passed, Ct))).TabId!.Value;
        var gated = new GatedApp { Host = new Uri(FakeDockApp.Origin).Host, BackendUrl = "http://192.168.1.20:8080" };
        await _fixture.Host.UpdateAsync(async db =>
        {
            db.GatedApps.Add(gated);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(HomePort.Web.Gate.GateSettings.Section, new HomePort.Web.Gate.GateSettings { ProxyEnabled = true }, Ct);
            await db.SaveChangesAsync(Ct);
        });
        await _fixture.Host.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>().ReloadAsync(Ct);
        try
        {
            // The gate's own framing headers would pass the check, which then proves nothing about the app.
            var outcome = await InScopeAsync(services => DockConnect.CheckAgainAsync(services, admin, tabId, Host, Ct));

            Assert.False(outcome.Succeeded);
            Assert.Contains("gate serves this app", outcome.Message, StringComparison.Ordinal);
        }
        finally
        {
            await _fixture.Host.UpdateAsync(async db =>
            {
                await db.GatedApps.Where(a => a.Id == gated.Id).ExecuteDeleteAsync(Ct);
                await new SettingsStore(db, TimeProvider.System).SaveAsync(HomePort.Web.Gate.GateSettings.Section, new HomePort.Web.Gate.GateSettings(), Ct);
            });
            await _fixture.Host.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>().ReloadAsync(Ct);
        }
    }

    private Task<bool> BlockedAsync(int tabId) => InScopeAsync(async services =>
    {
        var tab = await services.GetRequiredService<HomePortDb>().Tabs.AsNoTracking().SingleAsync(t => t.Id == tabId, Ct);
        return (await HomePort.Web.Tabs.TabFrameHints.LoadAsync(services.GetRequiredService<SettingsStore>(), Ct)).IsBlocked(tab, Host);
    });
}

/// <summary>The pairing store on its own: expiry, one try at a time, and what goes back into the editor.</summary>
public sealed class DockPairingStoreTests
{
    private static readonly CurrentUser Admin = new(1, "admin", GroupLevels.Admin, "session-1");

    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);

    private (DockPairing Pairing, string State) Started()
    {
        var pairing = new DockPairing(_clock);
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest, FakeDockApp.Origin, out _)!;
        return (pairing, pairing.Start(Admin, new Uri("https://homepage.example.test/"), manifest, new DockRequest([], [], [], false), new Tab { Name = "x" }));
    }

    [Fact]
    public void A_pairing_expires_after_ten_minutes_and_what_was_filled_in_after_an_hour()
    {
        var (pairing, state) = Started();

        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(DockTurn.Open, pairing.Look(state, Admin).Turn);
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(DockTurn.Over, pairing.Begin(state, Admin).Turn);
        Assert.True(pairing.GiveUp(state, Admin, keep: true));
        _clock.Advance(TimeSpan.FromMinutes(50));
        Assert.Null(pairing.TakeReturning(Admin));
    }

    [Fact]
    public void A_failed_try_doesnt_make_a_pairing_last_longer()
    {
        var (pairing, state) = Started();
        _clock.Advance(TimeSpan.FromMinutes(9));
        pairing.End(pairing.Begin(state, Admin).Pending!, DockTurn.Open);

        _clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(DockTurn.Over, pairing.Begin(state, Admin).Turn);
    }

    [Fact]
    public void A_pairing_that_is_being_finished_or_is_done_cant_be_begun_or_given_up()
    {
        var (pairing, state) = Started();

        var (turn, pending) = pairing.Begin(state, Admin);
        Assert.Equal(DockTurn.Open, turn);
        Assert.Equal(DockTurn.Busy, pairing.Begin(state, Admin).Turn);
        Assert.False(pairing.GiveUp(state, Admin, keep: true));
        pairing.End(pending!, DockTurn.Done);
        Assert.Equal(DockTurn.Done, pairing.Begin(state, Admin).Turn);
        Assert.False(pairing.GiveUp(state, Admin, keep: true));
    }

    /// <summary>Does something at the next look at the clock. <c>Begin</c> looks between finding a pairing and taking its lock.</summary>
    private sealed class InterruptedClock : TimeProvider
    {
        public Action? Next { get; set; }

        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            var next = Next;
            Next = null;
            next?.Invoke();
            return DateTimeOffset.UnixEpoch + Ahead;
        }
    }

    [Fact]
    public void A_pairing_given_up_while_a_finish_was_about_to_start_isnt_finished()
    {
        var clock = new InterruptedClock();
        var pairing = new DockPairing(clock);
        var state = Start(pairing);
        var givenUp = false;
        clock.Next = () => givenUp = pairing.GiveUp(state, Admin, keep: true);

        var (turn, _) = pairing.Begin(state, Admin);

        Assert.True(givenUp);
        Assert.Equal(DockTurn.Unknown, turn);
        Assert.NotNull(pairing.TakeReturning(Admin));
    }

    [Fact]
    public void A_pairing_dropped_for_newer_ones_while_a_finish_was_about_to_start_isnt_finished()
    {
        var clock = new InterruptedClock();
        var pairing = new DockPairing(clock);
        var state = Start(pairing);
        clock.Ahead = TimeSpan.FromSeconds(1);
        clock.Next = () => StartMany(pairing);

        Assert.Equal(DockTurn.Unknown, pairing.Begin(state, Admin).Turn);
    }

    [Fact]
    public void A_pairing_that_is_being_finished_isnt_dropped_for_newer_ones()
    {
        var clock = new InterruptedClock();
        var pairing = new DockPairing(clock);
        var state = Start(pairing);
        var pending = pairing.Begin(state, Admin).Pending!;
        clock.Ahead = TimeSpan.FromSeconds(1);

        StartMany(pairing);
        pairing.End(pending, DockTurn.Done);

        Assert.Equal(DockTurn.Done, pairing.Look(state, Admin).Turn);
    }

    private static string Start(DockPairing pairing) =>
        pairing.Start(Admin, new Uri("https://homepage.example.test/"), DockManifest.Parse(FakeDockApp.DefaultManifest, FakeDockApp.Origin, out _)!, new DockRequest([], [], [], false), new Tab { Name = "x" });

    private static void StartMany(DockPairing pairing)
    {
        for (var i = 0; i < 64; i++)
        {
            Start(pairing);
        }
    }

    [Fact]
    public void Only_the_session_that_started_a_pairing_gets_anything_back_and_only_once()
    {
        var (pairing, state) = Started();
        var other = Admin with { SessionId = "session-2" };

        Assert.Equal((DockTurn.Unknown, null), pairing.Look(state, other));
        Assert.False(pairing.GiveUp(state, other, keep: true));
        Assert.True(pairing.GiveUp(state, Admin, keep: true));
        Assert.Null(pairing.TakeReturning(other));
        Assert.NotNull(pairing.TakeReturning(Admin));
        Assert.Null(pairing.TakeReturning(Admin));
        Assert.Equal(DockTurn.Unknown, pairing.Begin(state, Admin).Turn);
    }
}
