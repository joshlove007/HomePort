using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Dock;

public sealed class DockGateTests
{
    private static readonly Uri Host = new("https://homepage.example.test/");
    private static readonly Uri App = new("https://ship.example.test/");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    // Only there to stop a hang: a loaded machine can take longer than the app's own few seconds.
    private static readonly TimeSpan Patient = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Gated_pairing_requires_every_setting_and_explicit_acknowledgement()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Host.ToString())] };
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"url\": \"/\"", "\"url\": \"/\", \"hostGate\": \"allowed\"", StringComparison.Ordinal), App.ToString().TrimEnd('/'), out _)!;
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = "ship.example.test", BackendUrl = "http://10.0.0.9", HostOnlyCookie = true });
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var info = await DockGate.ReadAsync(services, App, Host, Ct);
        Assert.True(info.Gated);
        Assert.Null(info.Problem);
        Assert.Contains("Acknowledge", DockGate.Refusal(info, manifest), StringComparison.Ordinal);
        Assert.Null(DockGate.Refusal(info, manifest, true));
        Assert.Contains("doesn't allow", DockGate.Refusal(info, DockManifest.Parse(FakeDockApp.DefaultManifest, manifest.Origin, out _)!, true), StringComparison.Ordinal);

        var entry = factory.Services.GetRequiredService<GateConfig>().Routes.Single();
        Assert.True(entry.HostOnlyCookie);
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = false, RetireLegacySessionCookie = true }, Ct);
        });
        Assert.Contains("Only for forward auth", (await DockGate.ReadAsync(services, App, Host, Ct)).Problem, StringComparison.Ordinal);
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true }, Ct);
        });
        Assert.Contains("legacy", (await DockGate.ReadAsync(services, App, Host, Ct)).Problem, StringComparison.Ordinal);
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            db.GatedApps.Single().PassPortalCookies = true;
            await db.SaveChangesAsync(Ct);
        });
        Assert.Contains("Pass the Organizr cookie", (await DockGate.ReadAsync(services, App, Host, Ct)).Problem, StringComparison.Ordinal);
        Assert.Contains("same site", (await DockGate.ReadAsync(services, App, new Uri("https://homepage.other.test"), Ct)).Problem, StringComparison.Ordinal);
        Assert.Contains("trailing dot", (await DockGate.ReadAsync(services, new Uri("https://ship.example.test./"), Host, Ct)).Problem, StringComparison.Ordinal);
    }

    /// <summary>HomePort used to take any two names under duckdns.org for one site: a pairing from then goes on, a new one is refused.</summary>
    [Fact]
    public async Task Only_a_gated_pairing_from_before_goes_on_across_two_sites()
    {
        var (host, app) = (new Uri("https://example-portal.duckdns.org/"), new Uri("https://example-ship.duckdns.org/"));
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", host.ToString())] };
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = app.Host, BackendUrl = "http://10.0.0.9", HostOnlyCookie = true });
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Assert.Contains("same site", (await DockGate.ReadAsync(services, app, host, Ct)).Problem, StringComparison.Ordinal);

        var dock = new DockApp { Origin = DockRules.Origin(app), Gated = true };
        var tab = new Tab { Name = "SHIP", Url = app.ToString(), Type = TabType.NewWindow };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(DockApps.Section, new DockApps { Apps = new() { [tab.Id] = dock } }, Ct);
        });

        // What a tab left behind when it was set to open in a new window isn't a pairing.
        Assert.Contains("same site", (await DockGate.ReadAsync(services, app, host, Ct)).Problem, StringComparison.Ordinal);

        await factory.UpdateAsync(db => db.Tabs.Where(t => t.Id == tab.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.Type, TabType.Iframe), Ct));
        Assert.Null((await DockGate.ReadAsync(services, app, host, Ct)).Problem);
        Assert.Null(await DockGate.CurrentAsync(services, dock, Ct));
        Assert.Empty(await DockGate.CurrentManyAsync(services, [new(tab.Id, dock)], Ct));
        Assert.Contains("same site", (await DockGate.ReadAsync(services, app, new Uri("https://portal.example.com/"), Ct)).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_public_proof_is_host_bound_single_use_and_never_an_echo()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Host.ToString())] };
        await using var app = new FakeDockApp();
        var observed = new List<string>();
        var fake = new FakeProof(factory.Services, observed);
        var settings = new DockFetchSettings(Patient, (_, _) => fake);
        await using var scope = factory.Services.CreateAsyncScope();
        var proof = scope.ServiceProvider.GetRequiredService<DockGateProof>();

        Assert.Equal(DockProof.Passed, await proof.CheckAsync(App, settings, Ct));
        Assert.Equal(2, observed.Count);
        Assert.NotEqual(observed[0], observed[1]);
        Assert.Equal(64, observed[1].Length);
        Assert.Equal(DockProof.Different, await proof.CheckAsync(App, new DockFetchSettings(Patient, (_, _) => new FakeProof(factory.Services, observed, wrong: true)), Ct));
        Assert.Equal(DockProof.Different, await proof.CheckAsync(App, new DockFetchSettings(Patient, (_, _) => new FakeProof(factory.Services, observed, host: "other.example.test")), Ct));
        Assert.Equal(DockProof.Inconclusive, await proof.CheckAsync(App, new DockFetchSettings(Patient, (_, _) => new FakeProof(factory.Services, observed, fail: true)), Ct));
        Assert.Equal(DockProof.Inconclusive, await proof.CheckAsync(App, new DockFetchSettings(Patient, (_, _) => new FakeProof(factory.Services, observed, status: 503)), Ct));
    }

    [Fact]
    public async Task The_enabled_gate_answers_the_public_proof_before_access()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Host.ToString())] };
        await ConfigureGateAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var proof = scope.ServiceProvider.GetRequiredService<DockGateProof>();
        var handler = factory.Server.CreateHandler();
        using var publicHandler = handler;
        var settings = new DockFetchSettings(Patient, (_, _) => new KeptHandler(handler));

        Assert.Equal(DockProof.Passed, await proof.CheckAsync(App, settings, Ct));
    }

    [Fact]
    public async Task Backend_fetches_preserve_the_public_host_and_never_send_credentials()
    {
        await using var app = new FakeDockApp();
        await using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", Host.ToString())],
            TestServices = services => services.AddSingleton(new DockFetchSettings(Patient, (_, _) => new KeptHandler(app.Handler))
            {
                BackendHandler = _ => new KeptHandler(app.Handler),
            }),
        };
        await ConfigureGateAsync(factory);
        var fetch = factory.Services.GetRequiredService<DockFetch>();

        var manifest = (await fetch.ManifestAsync(App, Host, Ct)).Value!;
        app.FrameAncestors.Add(Host.ToString().TrimEnd('/'));
        Assert.NotNull((await fetch.FramingAsync(new Uri(manifest.EmbedUrl), Host, true, Ct)).Value);
        Assert.NotNull(await fetch.IconAsync(manifest, Host, Ct));
        app.RootRedirects = 1;
        Assert.NotNull((await fetch.FramingAsync(new Uri(manifest.EmbedUrl), Host, true, Ct)).Value);
        Assert.All(app.Requests, request =>
        {
            Assert.Equal(App.Host, request.Host);
            Assert.Equal(App.Host, request.ForwardedHost);
            Assert.Equal("https", request.ForwardedProto);
            Assert.Equal("127.0.0.1", request.ForwardedFor);
            Assert.Equal(string.Empty, request.Cookie);
            Assert.Equal(string.Empty, request.Authorization);
            Assert.Equal(string.Empty, request.Identity);
        });
        Assert.Equal("http://127.0.0.1:8181/base/frame?x=1", DockFetch.BackendUrl(
            new GatedApp { Host = App.Host, BackendUrl = "http://127.0.0.1:8181/base/" }, new Uri(App, "/frame?x=1")).AbsoluteUri);
    }

    [Fact]
    public async Task Gate_status_and_required_settings_pause_the_existing_pairing()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Host.ToString())] };
        await ConfigureGateAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var ordinary = new DockApp { Origin = App.ToString().TrimEnd('/') };
        Assert.Equal(DockGate.Changed, await DockGate.CurrentAsync(services, ordinary, Ct));
        var gated = new DockApp { Origin = ordinary.Origin, Gated = true };
        Assert.Null(await DockGate.CurrentAsync(services, gated, Ct));
        var many = await DockGate.CurrentManyAsync(services, [new(1, ordinary), new(2, gated)], Ct);
        Assert.Equal(DockGate.Changed, many[1]);
        Assert.False(many.ContainsKey(2));
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Single().InjectBar = true;
            await db.SaveChangesAsync(Ct);
        });
        Assert.Contains("bar", await DockGate.CurrentAsync(services, gated, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Turning_the_gate_off_and_on_never_revives_an_old_pairing()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Host.ToString())] };
        await ConfigureGateAsync(factory);
        await factory.UpdateAsync(async db =>
        {
            var tab = new Tab { Name = "Gated transition", Url = App.ToString(), Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(DockApps.Section, new DockApps { Apps = new() { [tab.Id] = new DockApp { Origin = App.ToString().TrimEnd('/'), Gated = true } } }, Ct);
        });
        await factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings(), Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var dock = (await DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), Ct)).Apps.Values.Single();
        Assert.True(dock.GatedChanged);
        Assert.True(dock.GatedPaused);
        Assert.Equal(DockGate.Changed, await DockGate.CurrentAsync(services, dock, Ct));
    }

    [Fact]
    public async Task A_withdrawn_gated_manifest_converts_the_tab_to_a_new_window()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Host.ToString())] };
        await ConfigureGateAsync(factory);
        var admin = await factory.AddUserAsync("dock-withdraw", GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);
        var old = DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"url\": \"/\"", "\"url\": \"/\", \"hostGate\": \"allowed\"", StringComparison.Ordinal), App.ToString().TrimEnd('/'), out _)!;
        await factory.UpdateAsync(async db =>
        {
            var tab = new Tab { Name = "Withdraw", Url = App.ToString(), Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(DockApps.Section, new DockApps { Apps = new() { [tab.Id] = new DockApp { Origin = old.Origin, Gated = true, Manifest = old.Json } } }, Ct);
        });
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, db.Sessions.Single().Id);
        var tabId = db.Tabs.Single().Id;
        var fresh = DockManifest.Parse(FakeDockApp.DefaultManifest, old.Origin, out _)!;
        var different = DockManifest.Parse(fresh.Json.Replace(fresh.Id, "other.app", StringComparison.Ordinal), old.Origin, out _)!;
        Assert.False(await DockConnect.WithdrawIfNeededAsync(services, caller, tabId, different, Ct));
        Assert.True(await DockConnect.WithdrawIfNeededAsync(services, caller, tabId, fresh, Ct));
        Assert.Equal(TabType.NewWindow, (await db.Tabs.FindAsync([tabId], Ct))!.Type);
        Assert.Null(await DockApps.FindAsync(services.GetRequiredService<SettingsStore>(), tabId, Ct));
    }

    [Fact]
    public async Task A_gated_pairing_requires_public_proof_and_a_backend_framing_answer()
    {
        await using var app = new FakeDockApp();
        var proof = new List<string>();
        var wrong = false;
        HomePortFactory? holder = null;
        await using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", Host.ToString())],
            TestServices = services => services.AddSingleton(new DockFetchSettings(Patient, (_, _) => new FakeProof(holder!.Services, proof, wrong))
            {
                BackendHandler = _ => new KeptHandler(app.Handler),
            }),
        };
        holder = factory;
        await ConfigureGateAsync(factory);
        var admin = await factory.AddUserAsync("dock-gated", GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, db.Sessions.Single().Id);
        var manifest = (await DockConnect.FindAsync(services, caller, App.ToString(), Host, Ct)).Value!;
        manifest = DockManifest.Parse(manifest.Json.Replace("\"url\": \"/\"", "\"url\": \"/\", \"hostGate\": \"allowed\"", StringComparison.Ordinal), manifest.Origin, out _)!;
        app.FrameAncestors.Add(Host.ToString().TrimEnd('/'));
        var request = new DockRequest([], [], [], false) { GatedAcknowledged = true };
        var tab = new Tab { Name = "Gated", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User };
        db.Tabs.Add(tab);
        await db.SaveChangesAsync(Ct);
        db.GatedApps.Single().TabId = tab.Id;
        await db.SaveChangesAsync(Ct);

        wrong = true;
        var failed = await DockConnect.ConnectManuallyAsync(services, caller, Host, manifest, request, tab, Confirmed.Passed, Ct);
        Assert.Contains("gate serves", failed.Message, StringComparison.Ordinal);
        Assert.False(failed.Succeeded);
        wrong = false;
        var saved = await DockConnect.ConnectManuallyAsync(services, caller, Host, manifest, request, tab, Confirmed.Passed, Ct);
        Assert.True(saved.Succeeded, saved.Message);
        Assert.True((await DockApps.FindAsync(services.GetRequiredService<SettingsStore>(), saved.TabId!.Value, Ct))!.Gated);
        Assert.True(await db.GatedApps.AnyAsync(a => a.TabId == tab.Id, Ct));
        Assert.Equal(App.ToString(), (await db.Tabs.FindAsync([tab.Id], Ct))!.Url);
        tab.GroupId = GroupLevels.Admin;
        var synced = await AppAddresses.SyncAsync(db, services, caller, TimeProvider.System, tab, new AppAddressRequest(), Confirmed.Done);
        Assert.NotNull(synced.Outcome);
        Assert.Equal(GroupLevels.Admin, db.GatedApps.Single().MinGroupId);

        wrong = true;
        var recheck = await DockConnect.CheckAgainAsync(services, caller, saved.TabId.Value, Host, Ct);
        Assert.False(recheck.Succeeded);
        Assert.True((await DockApps.FindAsync(services.GetRequiredService<SettingsStore>(), saved.TabId.Value, Ct))!.GatedChanged);
    }

    [Fact]
    public async Task Fix_it_says_every_setting_in_the_way_and_changes_just_those_once_confirmed()
    {
        await using var app = new FakeDockApp();
        await using var factory = GatedFactory(app);
        await ConfigureGateAsync(factory);
        app.Manifest = GateAllowed(app.Manifest);
        var admin = await factory.AddUserAsync("fix-admin", GroupLevels.Admin);
        var helper = await factory.AddUserAsync("fix-helper", GroupLevels.CoAdmin);
        using var client = await factory.SignedInClientAsync(admin);
        await factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(SigninSettings.Section, new SigninSettings { MaxLoginAttempts = 7 }, Ct);
            var entry = db.GatedApps.Single();
            (entry.PreserveHost, entry.InjectBar, entry.Framing, entry.FixHttpRedirects, entry.PassPortalCookies, entry.HostOnlyCookie) =
                (false, true, GateFraming.AllowHomePort, true, true, false);
            (entry.MinGroupId, entry.AllowLocalBackend, entry.ExtraFrameAncestors) = (GroupLevels.PowerUser, true, ["https://dash.example.test"]);
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        // A sign-in just now would do for somebody with nothing to confirm with.
        await factory.UpdateAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, DateTime.UtcNow.AddHours(-1)), Ct));
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, db.Sessions.Single().Id);

        var found = await DockConnect.FindAsync(services, caller, App.ToString(), Host, Ct);
        Assert.Null(found.Value);
        Assert.True(found.GateProblem);
        Assert.Equal(Enum.GetValues<DockGateSetting>(), found.GateFixes!.Changes.Select(fix => fix.Setting));
        Assert.All(found.GateFixes.Changes, fix => Assert.StartsWith("Admin > ", fix.Change, StringComparison.Ordinal));
        DockGateSetting[] shown = [.. found.GateFixes.Changes.Select(fix => fix.Setting)];
        var framing = found.GateFixes.Changes.Single(fix => fix.Setting == DockGateSetting.Framing).Change;
        Assert.Contains("Until it's docked, only HomePort can show pages where the app doesn't say", framing, StringComparison.Ordinal);
        Assert.Contains("https://dash.example.test", framing, StringComparison.Ordinal);

        var asked = await DockGate.FixAsync(AdminCall.ForPage(services, caller), App, Host, shown, Ct);
        Assert.Equal(HomePort.Web.Auth.ConfirmGroup.Addresses, asked!.Ask?.Group);
        var unseen = await DockGate.FixAsync(AdminCall.ForPage(services, caller) with { Confirmation = Confirmed.Passed }, App, Host, shown[1..], Ct);
        Assert.Equal(StatusCodes.Status409Conflict, unseen?.Status);
        var refused = await DockGate.FixAsync(Confirmed.Page(services, helper) with { Confirmation = Confirmed.Passed }, App, Host, shown, Ct);
        Assert.Equal(StatusCodes.Status403Forbidden, refused?.Status);
        Assert.False((await services.GetRequiredService<SettingsStore>().GetAsync<SigninSettings>(SigninSettings.Section, Ct)).RetireLegacySessionCookie);
        Assert.True((await db.GatedApps.AsNoTracking().SingleAsync(Ct)).InjectBar);

        Assert.Null(await DockGate.FixAsync(AdminCall.ForPage(services, caller) with { Confirmation = Confirmed.Passed }, App, Host, shown, Ct));
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);

        var signin = await services.GetRequiredService<SettingsStore>().GetAsync<SigninSettings>(SigninSettings.Section, Ct);
        Assert.True(signin is { RetireLegacySessionCookie: true, OrganizrCookieForwardAuthOnly: true, MaxLoginAttempts: 7 });
        var saved = await db.GatedApps.AsNoTracking().SingleAsync(Ct);
        Assert.True(saved is { PreserveHost: true, InjectBar: false, Framing: GateFraming.AppOrHomePort, FixHttpRedirects: false, PassPortalCookies: false, HostOnlyCookie: true });
        Assert.True(saved is { MinGroupId: GroupLevels.PowerUser, AllowLocalBackend: true, BackendUrl: "http://127.0.0.1:8181/", Enabled: true });
        var audit = await db.AuditLog.AsNoTracking().Select(entry => entry.Action).ToListAsync(Ct);
        Assert.Contains("signin.settings", audit);
        Assert.Contains("gate.app.update", audit);
        Assert.NotNull((await DockConnect.FindAsync(services, caller, App.ToString(), Host, Ct)).Value);
        // Pressed twice, or fixed elsewhere: nothing left to do.
        Assert.Null(await DockGate.FixAsync(AdminCall.ForPage(services, caller), App, Host, shown, Ct));
    }

    [Fact]
    public async Task Nobody_is_asked_to_change_settings_for_an_app_that_cannot_dock_anyway()
    {
        await using var app = new FakeDockApp();
        await using var factory = GatedFactory(app);
        await ConfigureGateAsync(factory);
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(SigninSettings.Section, new SigninSettings(), Ct));
        var admin = await factory.AddUserAsync("no-fix-admin", GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, services.GetRequiredService<HomePortDb>().Sessions.Single().Id);

        // It has a manifest, but doesn't allow HomePort's gate: that's the reason shown, whatever the settings are.
        var notAllowed = await DockConnect.FindAsync(services, caller, App.ToString(), Host, Ct);
        var info = await DockGate.ReadAsync(services, App, Host, Ct);
        app.ManifestContentType = "text/html";
        var noDock = await DockConnect.FindAsync(services, caller, App.ToString(), Host, Ct);

        Assert.NotNull(info.Problem);
        Assert.Contains("doesn't allow gated docking", DockGate.Refusal(info, notAllowed.Value!, true), StringComparison.Ordinal);
        Assert.True(noDock is { Value: null, GateProblem: false, GateFixes: null });
    }

    private static string GateAllowed(string manifest) => manifest.Replace("\"url\": \"/\"", "\"url\": \"/\", \"hostGate\": \"allowed\"", StringComparison.Ordinal);

    private static HomePortFactory GatedFactory(FakeDockApp app) => new()
    {
        Settings = [("HomePort:PublicUrl", Host.ToString())],
        TestServices = services => services.AddSingleton(new DockFetchSettings(Patient, (_, _) => new KeptHandler(app.Handler)) { BackendHandler = _ => new KeptHandler(app.Handler) }),
    };

    private static async Task ConfigureGateAsync(HomePortFactory factory)
    {
        await factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            await store.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = App.Host, BackendUrl = "http://127.0.0.1:8181/", HostOnlyCookie = true });
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
    }

    private sealed class FakeProof(IServiceProvider services, List<string> observed, bool wrong = false, bool fail = false, string? host = null, int status = 200) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var nonce = request.RequestUri!.Segments.Last();
            observed.Add(nonce);
            if (fail)
            {
                throw new HttpRequestException("network");
            }

            if (status != 200)
            {
                return new((System.Net.HttpStatusCode)status);
            }

            if (wrong)
            {
                return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("wrong") };
            }

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString(host ?? request.RequestUri.Host);
            context.Request.Method = "GET";
            context.Response.Body = new MemoryStream();
            var gate = services.GetRequiredService<GateConfig>().Routes.FirstOrDefault() ?? GateConfig.ToRoute(
                new GatedApp { Host = App.Host, BackendUrl = "http://127.0.0.1" }, [], null, [], 1)!;
            await DockGateProof.AnswerAsync(context, gate, nonce);
            context.Response.Body.Position = 0;
            var answer = await new StreamReader(context.Response.Body).ReadToEndAsync(cancellationToken);
            observed.Add(answer);
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(answer) };
        }
    }
}
