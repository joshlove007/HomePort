using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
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

        Confirmed.Again(_fixture.Host.Services, admin);
        Assert.NotNull((await Start()).Url);
        var connected = await Connect();
        Assert.True(connected.Succeeded, connected.Message);

        // Newer files at the same address don't ask, another page there does.
        await _fixture.Host.UpdateAsync(db => db.Sessions.Where(s => s.Id == admin.SessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Id, "asked-later"), Ct));
        var later = admin with { SessionId = "asked-later" };
        Task<HomePort.Web.Admin.AdminError?> Use(string json) => InScopeAsync(services => DockConnect.UseManifestAsync(
            services, later, connected.TabId!.Value, DockManifest.Parse(json, FakeDockApp.Origin, out _)!, Host, new HomePort.Web.Auth.Confirmation(null), Ct));
        var changed = System.Text.Json.Nodes.JsonNode.Parse(manifest.Json)!.AsObject();
        changed["version"] = "99.1";
        Assert.Null(await Use(changed.ToJsonString()));
        changed["embed"] = new System.Text.Json.Nodes.JsonObject { ["url"] = "/elsewhere" };
        Assert.Equal("stepup.needs-2fa", (await Use(changed.ToJsonString()))?.Code);
        Assert.Equal(manifest.EmbedUrl, (await SavedAsync("Asked")).Tab!.Url);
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
/// <summary>The pairing store on its own: expiry and the single use.</summary>
public sealed class DockPairingStoreTests
{
    [Fact]
    public void A_pairing_expires_after_ten_minutes()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var pairing = new DockPairing(clock);
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, "session-1");
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest, FakeDockApp.Origin, out _)!;
        var state = pairing.Start(admin, new Uri("https://homepage.example.test/"), manifest, new DockRequest([], [], [], false), new Tab { Name = "x" });

        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.NotNull(pairing.Peek(state, admin));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(pairing.Take(state, admin));
    }
}
