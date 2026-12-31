using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>LAN-only apps and path rules, through a real gate with a backend that echoes what it got.</summary>
public sealed class GateAccessFixture : IAsyncLifetime
{
    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com"), (SharedCookie.Setting, SharedCookie.Domain)] };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true, LanNetworks = ["192.168.0.0/24"] });
            db.GatedApps.AddRange(
                new GatedApp { Host = "solver.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.LanOnly, HostOnlyCookie = true, InjectBar = true },
                new GatedApp
                {
                    Host = "barlan.example.com",
                    BackendUrl = Backend.Url,
                    AllowLocalBackend = true,
                    HostOnlyCookie = true,
                    InjectBar = true,
                    PathRules = [new GatePathRule { Prefix = "/.homeport", Access = GatePathAccess.LanOnly }],
                },
                new GatedApp
                {
                    Host = "vault.example.com",
                    BackendUrl = Backend.Url,
                    AllowLocalBackend = true,
                    Mode = GateMode.Lan,
                    MinGroupId = GroupLevels.User,
                    PathRules =
                    [
                        new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Admin },
                        new GatePathRule { Prefix = "/api", Access = GatePathAccess.Public },
                        new GatePathRule { Prefix = "/api/internal", Access = GatePathAccess.LanOnly },
                    ],
                });
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public sealed class GateAccessTests(GateAccessFixture fixture) : IClassFixture<GateAccessFixture>
{
    private const string Proxy = "127.0.0.1";
    private const string LanClient = "192.168.0.10";
    private const string Outside = "203.0.113.6";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_lan_only_app_lets_lan_clients_in_and_refuses_everyone_else_without_a_sign_in_path()
    {
        var admin = await SessionAsync(GroupLevels.Admin);

        using var lan = await SendAsync("solver.example.com", "/v1", clientIp: LanClient);
        using var direct = await SendAsync("solver.example.com", "/v1", from: "192.168.0.11", clientIp: null);
        using var outside = await SendAsync("solver.example.com", "/v1", clientIp: Outside);
        using var outsidePage = await SendAsync("solver.example.com", "/", clientIp: Outside, html: true);
        using var outsideAdmin = await SendAsync("solver.example.com", "/", admin, clientIp: Outside, html: true);
        using var spoofed = await SendAsync("solver.example.com", "/", from: "203.0.113.5", clientIp: LanClient);
        using var proxyNamesNobody = await SendAsync("solver.example.com", "/", clientIp: null);
        using var handshake = await SendAsync("solver.example.com", GateMiddleware.HandshakePath + "?code=x&rd=/", clientIp: Outside, html: true);

        Assert.Equal(HttpStatusCode.OK, lan.StatusCode);
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
        Assert.Empty(await outside.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(HttpStatusCode.Forbidden, outsidePage.StatusCode);
        Assert.Contains("Only on the local network", await outsidePage.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.DoesNotContain("signin", await outsidePage.Content.ReadAsStringAsync(Cancel), StringComparison.OrdinalIgnoreCase);
        Assert.Null(outsidePage.Headers.Location);
        Assert.Equal(HttpStatusCode.Forbidden, outsideAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, spoofed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, proxyNamesNobody.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, handshake.StatusCode);
    }

    [Fact]
    public async Task The_gates_own_paths_are_refused_off_the_lan_under_a_lan_only_app_or_rule()
    {
        using var appScript = await SendAsync("solver.example.com", BarScript.Path, clientIp: Outside);
        using var ruleScript = await SendAsync("barlan.example.com", BarScript.Path, clientIp: Outside);
        using var ruleScriptOtherCase = await SendAsync("barlan.example.com", "/.HOMEPORT/bar.js", clientIp: Outside);
        using var ruleHandshake = await SendAsync("barlan.example.com", GateMiddleware.HandshakePath + "?code=x&rd=/", clientIp: Outside, html: true);
        using var lanScript = await SendAsync("barlan.example.com", BarScript.Path, clientIp: LanClient);
        using var lanAppScript = await SendAsync("solver.example.com", BarScript.Path, clientIp: LanClient);
        using var lanHandshake = await SendAsync("barlan.example.com", GateMiddleware.HandshakePath + "?code=x&rd=/", clientIp: LanClient, html: true);

        Assert.Equal(HttpStatusCode.Forbidden, appScript.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, ruleScript.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, ruleScriptOtherCase.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, ruleHandshake.StatusCode);
        Assert.Contains("Only on the local network", await ruleHandshake.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, lanScript.StatusCode);
        Assert.Equal(HttpStatusCode.OK, lanAppScript.StatusCode);
        // A shared cache must not hand a LAN-only script to anyone else.
        Assert.True(lanScript.Headers.CacheControl?.Private);
        Assert.False(lanScript.Headers.CacheControl?.Public);
        Assert.True(lanAppScript.Headers.CacheControl?.Private);
        // On the LAN the handshake runs as usual (here: a made-up code, so the expired-link page).
        Assert.Equal(HttpStatusCode.BadRequest, lanHandshake.StatusCode);
    }

    [Fact]
    public async Task A_sign_in_path_rule_takes_the_lan_bypass_away_and_asks_for_its_own_group()
    {
        var user = await SessionAsync(GroupLevels.User);
        var admin = await SessionAsync(GroupLevels.Admin);

        using var lanHome = await SendAsync("vault.example.com", "/", clientIp: LanClient);
        using var lanAdminPage = await SendAsync("vault.example.com", "/admin/users", clientIp: LanClient, html: true);
        using var lanUserOnAdmin = await SendAsync("vault.example.com", "/admin", user, clientIp: LanClient);
        using var lanAdmin = await SendAsync("vault.example.com", "/admin", admin, clientIp: LanClient);
        using var outsideHome = await SendAsync("vault.example.com", "/", clientIp: Outside);
        using var outsideUser = await SendAsync("vault.example.com", "/", user, clientIp: Outside);

        Assert.Equal(HttpStatusCode.OK, lanHome.StatusCode);
        Assert.Equal(HttpStatusCode.Found, lanAdminPage.StatusCode);
        Assert.StartsWith("https://portal.example.com/signin?rd=", lanAdminPage.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, lanUserOnAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.OK, lanAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, outsideHome.StatusCode);
        // The app's own group (User) still lets the user in off the /admin prefix.
        Assert.Equal(HttpStatusCode.OK, outsideUser.StatusCode);
    }

    [Fact]
    public async Task Public_and_lan_only_rules_open_and_close_their_paths_longest_first()
    {
        using var api = await SendAsync("vault.example.com", "/api/sync", clientIp: Outside);
        using var internalOutside = await SendAsync("vault.example.com", "/api/internal/x", clientIp: Outside);
        using var internalLan = await SendAsync("vault.example.com", "/api/internal/x", clientIp: LanClient);
        using var apiLookalike = await SendAsync("vault.example.com", "/apis", clientIp: Outside);

        Assert.Equal(HttpStatusCode.OK, api.StatusCode);
        Assert.True(api.Headers.CacheControl?.Public, "An anonymous answer on a public path keeps the app's caching.");
        Assert.Equal(HttpStatusCode.Forbidden, internalOutside.StatusCode);
        Assert.Equal(HttpStatusCode.OK, internalLan.StatusCode);
        Assert.True(internalLan.Headers.CacheControl?.Private, "A LAN guest's answer is never shared.");
        Assert.Equal(HttpStatusCode.Unauthorized, apiLookalike.StatusCode);
    }

    [Theory]
    [InlineData("/Admin")]
    [InlineData("/ADMIN/users")]
    [InlineData("//admin")]
    [InlineData("/x/%2e%2e/admin")]
    [InlineData("/%2e%2e/admin")]
    [InlineData("/%2fadmin")]
    [InlineData("/x%2F..%2Fadmin")]
    [InlineData("/api%2F..%2Fadmin")]
    [InlineData("/api/..%5Cadmin")]
    [InlineData("/api;x/../admin")]
    [InlineData("/admin.")]
    [InlineData("/api/%252e%252e/admin")]
    public async Task Tricks_never_reach_a_protected_path_without_sign_in_even_from_the_lan(string path)
    {
        using var response = await SendAsync("vault.example.com", path, clientIp: LanClient);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(string host, string path, string? cookie = null, string? from = Proxy, string? clientIp = null, bool html = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost" + path));
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd(html ? "text/html" : "application/json");
        if (from is not null)
        {
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, from);
        }

        if (clientIp is not null)
        {
            request.Headers.Add("X-Forwarded-For", clientIp);
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }

    private async Task<string> SessionAsync(int groupId)
    {
        var user = await fixture.Factory.AddUserAsync("access-" + Guid.NewGuid().ToString("N")[..8], groupId);
        using var response = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        response.EnsureSuccessStatusCode();
        // The gate's requests come over https.
        return SigninFixture.OverHttps(SigninFixture.SetCookies(response).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
    }
}

public sealed class GatePathRuleTests
{
    private static GateRoute Route(GateMode mode, params GatePathRule[] rules) =>
        GateConfig.ToRoute(new GatedApp { Host = "app.example.com", BackendUrl = "http://192.168.1.10/", Mode = mode, MinGroupId = GroupLevels.User, PathPrefixes = ["/settings"], PathRules = [.. rules] }, [], null, [], 1)!;

    private static readonly GateRoute Vault = Route(GateMode.Lan,
        new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Admin },
        new GatePathRule { Prefix = "/admin/assets", Access = GatePathAccess.App },
        new GatePathRule { Prefix = "/api", Access = GatePathAccess.Public },
        new GatePathRule { Prefix = "/api/internal", Access = GatePathAccess.LanOnly });

    [Theory]
    [InlineData("/", "SignInUnlessLan", false, GroupLevels.User)]
    [InlineData("/administrator", "SignInUnlessLan", false, GroupLevels.User)]
    [InlineData("/admin", "SignIn", false, GroupLevels.Admin)]
    [InlineData("/admin/", "SignIn", false, GroupLevels.Admin)]
    [InlineData("/admin/users", "SignIn", false, GroupLevels.Admin)]
    [InlineData("/admin/assets/logo.png", "SignInUnlessLan", false, GroupLevels.User)]
    [InlineData("/api", "Open", false, GroupLevels.User)]
    [InlineData("/api/sync", "Open", false, GroupLevels.User)]
    [InlineData("/api/internal/x", "Open", true, GroupLevels.User)]
    [InlineData("/./admin", "SignIn", false, GroupLevels.Admin)]
    [InlineData("/x/../admin", "SignIn", false, GroupLevels.Admin)]
    [InlineData("/api/../admin", "SignIn", false, GroupLevels.Admin)]
    [InlineData("/../../admin", "SignIn", false, GroupLevels.Admin)]
    [InlineData("/admin/../api", "Open", false, GroupLevels.User)]
    [InlineData("/admin/assets/../users", "SignIn", false, GroupLevels.Admin)]
    public void The_longest_matching_prefix_decides_after_dot_segments_are_resolved(string path, string need, bool lanOnly, int group)
    {
        var access = GatePathRules.Access(Vault, new PathString(path));

        Assert.Equal((Enum.Parse<GateNeed>(need), lanOnly, group), (access.Need, access.LanOnly, access.MinGroupId));
    }

    [Theory]
    [InlineData("/Admin")]
    [InlineData("/ADMIN/users")]
    [InlineData("/API/../admin")]
    public void A_path_that_matches_a_rule_only_ignoring_case_gets_that_rule_too(string path)
    {
        var access = GatePathRules.Access(Vault, new PathString(path));

        Assert.Equal((GateNeed.SignIn, GroupLevels.Admin), (access.Need, access.MinGroupId));
    }

    [Fact]
    public void Case_never_opens_a_path_a_public_rule_names_in_another_case()
    {
        var access = GatePathRules.Access(Vault, new PathString("/API/sync"));

        Assert.Equal(GateNeed.SignInUnlessLan, access.Need);
    }

    [Theory]
    [InlineData("//admin")]
    [InlineData("/api//../admin")]
    [InlineData("/%2fadmin")]
    [InlineData("/api%2F..%2Fadmin")]
    [InlineData("/api/%2e%2e/admin")]
    [InlineData("/api\\..\\admin")]
    [InlineData("/api;x/../admin")]
    [InlineData("/admin.")]
    [InlineData("/admin /x")]
    [InlineData("/api/\u0000/admin")]
    public void A_path_backends_could_read_differently_gets_every_rule_at_once(string path)
    {
        var access = GatePathRules.Access(Vault, new PathString(path));

        Assert.Equal(new GateAccess(GateNeed.SignIn, true, GroupLevels.Admin, false), access);
    }

    [Fact]
    public void Without_rules_the_mode_decides_as_before()
    {
        Assert.Equal(GateNeed.SignIn, GatePathRules.Access(Route(GateMode.Gate), new PathString("//x")).Need);
        Assert.Equal(GateNeed.Open, GatePathRules.Access(Route(GateMode.Paths), new PathString("/public")).Need);
        Assert.Equal(GateNeed.SignIn, GatePathRules.Access(Route(GateMode.Paths), new PathString("/Settings")).Need);
        Assert.True(GatePathRules.Access(Route(GateMode.LanOnly), new PathString("/")).LanOnly);
        Assert.Equal(GateNeed.SignInUnlessLan, GatePathRules.Access(Route(GateMode.Lan), new PathString("/")).Need);
    }

    [Fact]
    public void A_lan_only_app_can_still_ask_for_sign_in_on_a_path()
    {
        var route = Route(GateMode.LanOnly, new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn });

        Assert.Equal(new GateAccess(GateNeed.Open, true, GroupLevels.User, true), GatePathRules.Access(route, new PathString("/")));
        Assert.Equal(new GateAccess(GateNeed.SignIn, true, GroupLevels.User, true), GatePathRules.Access(route, new PathString("/admin")));
        Assert.Equal(new GateAccess(GateNeed.SignIn, true, GroupLevels.User, true), GatePathRules.Access(route, new PathString("/x%2F..%2Fadmin")));
    }

    [Fact]
    public void The_app_form_shows_its_lan_networks_when_the_mode_or_any_path_rule_lets_the_lan_in()
    {
        Assert.False(new GateAppForm { Mode = GateMode.Gate }.NeedsLanNetworks);
        Assert.False(new GateAppForm { PathRules = [new() { Prefix = "/admin", Access = GatePathAccess.SignIn }] }.NeedsLanNetworks);
        Assert.True(new GateAppForm { Mode = GateMode.Lan }.NeedsLanNetworks);
        Assert.True(new GateAppForm { Mode = GateMode.LanOnly }.NeedsLanNetworks);
        Assert.True(new GateAppForm { PathRules = [new() { Prefix = "/internal", Access = GatePathAccess.LanOnly }] }.NeedsLanNetworks);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("/")]
    [InlineData("/a%2fb")]
    [InlineData("/a%20b")]
    [InlineData("/a\\b")]
    [InlineData("/a;b")]
    [InlineData("/a?b")]
    [InlineData("/a#b")]
    [InlineData("//a")]
    [InlineData("/a//b")]
    [InlineData("/./a")]
    [InlineData("/a/../b")]
    [InlineData("/a.")]
    [InlineData("/a /b")]
    public void Ambiguous_or_unusable_prefixes_are_refused(string prefix) =>
        Assert.NotNull(GatePathRules.PrefixError(prefix));

    [Fact]
    public void Rules_are_tidied_and_checked()
    {
        var (rules, error) = GatePathRules.Parse(
        [
            new GatePathRule { Prefix = " /admin/ ", Access = GatePathAccess.SignIn, MinGroupId = 0 },
            new GatePathRule { Prefix = "/api", Access = GatePathAccess.Public, MinGroupId = 3 },
            new GatePathRule { Prefix = "/café", Access = GatePathAccess.LanOnly },
        ]);

        Assert.Null(error);
        Assert.Equal(["/admin", "/api", "/café"], rules.Select(r => r.Prefix));
        Assert.Equal([0, null, null], rules.Select(r => r.MinGroupId));
        Assert.NotNull(GatePathRules.Parse([new() { Prefix = "/admin" }, new() { Prefix = "/Admin" }]).Error);
        Assert.NotNull(GatePathRules.Parse([new() { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Guest }]).Error);
        Assert.NotNull(GatePathRules.Parse([new() { Prefix = "/admin", Access = (GatePathAccess)9 }]).Error);
        Assert.NotNull(GatePathRules.Parse(Enumerable.Range(0, GatePathRules.MaxRules + 1).Select(i => new GatePathRule { Prefix = $"/p{i}" })).Error);
    }
}

public sealed class GateImportTests
{
    private const string Example = """
        {
          // Translated by hand from an nginx gate.
          "format": "homeport-gate/1",
          "lanNetworks": ["192.168.0.0/24"],
          "apps": [
            { "host": "sonarr.example.com", "upstream": "http://192.168.0.20:8989", "group": 4, "mode": "lan" },
            { "host": "flaresolverr.example.com", "upstream": "http://192.168.0.20:8191", "mode": "lan-only" },
            {
              "host": "vault.example.com", "upstream": "http://192.168.0.21:80", "group": "User", "mode": "lan",
              "allowUsers": ["import-friend"], "allowGroups": ["Power User"],
              "paths": [
                { "prefix": "/admin", "access": "sign-in", "group": 0 },
                { "prefix": "/api", "access": "public" },
              ],
            },
          ],
        }
        """;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_admin_form_saves_lan_only_apps_and_path_rules_and_audits_them()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("rules-admin", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        GateAppForm Form(Action<GateAppForm>? change = null)
        {
            var form = new GateAppForm { Host = "vault.example.com", BackendUrl = "http://192.168.1.10:80" };
            change?.Invoke(form);
            return form;
        }

        Task<AdminError?> Save(GateAppForm form) => RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done));

        foreach (var invalid in new Action<GateAppForm>[]
                 {
                     f => f.Mode = GateMode.LanOnly,
                     f => f.PathRules = [new() { Prefix = "/api", Access = GatePathAccess.LanOnly }],
                     f => f.PathRules = [new() { Prefix = "/a%2fb", Access = GatePathAccess.Public }],
                     f => f.PathRules = [new() { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Guest }],
                     f => f.Mode = (GateMode)42,
                 })
        {
            Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await Save(Form(invalid)))?.Status);
        }

        Assert.Null(await Save(Form(f => f.PathRules = [new() { Prefix = "/admin/", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Admin }])));
        var saved = await QueryAsync(factory, db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == "vault.example.com", Cancel));
        Assert.Equal("/admin", Assert.Single(saved.PathRules).Prefix);
        Assert.Equal(GroupLevels.Admin, saved.PathRules[0].MinGroupId);

        Assert.Null(await Save(Form(f => (f.Id, f.Mode, f.LanCidrs, f.PathRules) = (saved.Id, GateMode.LanOnly, "10.0.0.0/8", [new() { Prefix = "/admin", Access = GatePathAccess.SignIn }]))));
        var edited = GateAdmin.ToForm(await QueryAsync(factory, db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Id == saved.Id, Cancel)), new HashSet<int>(), new HashSet<int>());
        Assert.Null(await Save(edited));
        var audit = await QueryAsync(factory, db => db.AuditLog.AsNoTracking().Where(a => a.Action.StartsWith("gate.app")).OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync(Cancel));

        Assert.Equal(GateMode.LanOnly, edited.Mode);
        Assert.Null(Assert.Single(edited.PathRules).MinGroupId);
        Assert.Contains("Mode (Gate -> LanOnly)", audit[1], StringComparison.Ordinal);
        Assert.Contains("PathRules", audit[1], StringComparison.Ordinal);
        Assert.DoesNotContain("PathRules", audit[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_form_writes_an_app_made_public_when_it_starts_or_becomes_reachable_without_sign_in()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("public-admin", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        Task<AdminError?> Save(GateAppForm form) => RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done));
        Task<GateAppForm> EditAsync(string host) => QueryAsync(factory, async db =>
            GateAdmin.ToForm(await db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == host, Cancel), new HashSet<int>(), new HashSet<int>()));

        Assert.Null(await Save(new GateAppForm { Host = "jelly.example.com", BackendUrl = "http://192.168.1.10:8096", Mode = GateMode.Open }));
        Assert.Null(await Save(new GateAppForm { Host = "sonarr.example.com", BackendUrl = "http://192.168.1.10:8989" }));
        var jelly = await EditAsync("jelly.example.com");
        jelly.Maintenance = true;
        Assert.Null(await Save(jelly));
        var sonarr = await EditAsync("sonarr.example.com");
        sonarr.Mode = GateMode.Open;
        Assert.Null(await Save(sonarr));
        sonarr.Mode = GateMode.Gate;
        Assert.Null(await Save(sonarr));
        // Sign-in on some paths leaves the rest open: public too, unless "/" is one of them.
        (sonarr.Mode, sonarr.PathPrefixes) = (GateMode.Paths, "/");
        Assert.Null(await Save(sonarr));
        sonarr.PathPrefixes = "/admin";
        Assert.Null(await Save(sonarr));

        var made = await QueryAsync(factory, db => db.AuditLog.AsNoTracking().Where(a => a.Action == GateAdmin.PublicAction).OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Equal(3, made.Count);
        Assert.StartsWith($"Gated app {jelly.Id} 'jelly.example.com':", made[0], StringComparison.Ordinal);
        Assert.StartsWith($"Gated app {sonarr.Id} 'sonarr.example.com':", made[1], StringComparison.Ordinal);
        Assert.StartsWith($"Gated app {sonarr.Id} 'sonarr.example.com':", made[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_form_writes_one_paths_made_public_entry_per_save_that_opens_paths()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("public-paths-admin", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        Task<AdminError?> Save(GateAppForm form) => RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done));
        Task<GateAppForm> EditAsync(string host) => QueryAsync(factory, async db =>
            GateAdmin.ToForm(await db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == host, Cancel), new HashSet<int>(), new HashSet<int>()));
        GatePathRule Rule(string prefix, GatePathAccess access) => new() { Prefix = prefix, Access = access };

        // Two paths opened in one save are one entry.
        Assert.Null(await Save(new GateAppForm
        {
            Host = "vault.example.com", BackendUrl = "http://192.168.1.10:80", Mode = GateMode.Lan,
            PathRules = [Rule("/api", GatePathAccess.Public), Rule("/share", GatePathAccess.Public), Rule("/admin", GatePathAccess.SignIn)],
        }));
        var vault = await EditAsync("vault.example.com");
        vault.Maintenance = true;
        Assert.Null(await Save(vault));
        // A rule changed to public opens its path.
        vault.PathRules[2].Access = GatePathAccess.Public;
        Assert.Null(await Save(vault));
        // Rules on a LAN-only app never reach past the LAN; leaving LAN only opens them all.
        (vault.Mode, vault.LanCidrs) = (GateMode.LanOnly, "192.168.0.0/24");
        vault.PathRules.Add(Rule("/lan", GatePathAccess.Public));
        Assert.Null(await Save(vault));
        vault.Mode = GateMode.Lan;
        Assert.Null(await Save(vault));
        // Matching is case-sensitive, so a new spelling opens a new path; a rule under a public one opens nothing new.
        vault = await EditAsync("vault.example.com");
        vault.PathRules[1].Prefix = "/Share";
        vault.PathRules.Add(Rule("/api/v2", GatePathAccess.Public));
        Assert.Null(await Save(vault));
        // A path that looks like it holds a secret is counted, never written.
        vault.PathRules.Add(Rule("/hooks/token=abc123", GatePathAccess.Public));
        Assert.Null(await Save(vault));
        // An app that is public says so once, not path by path; and its paths were already open.
        Assert.Null(await Save(new GateAppForm { Host = "jelly.example.com", BackendUrl = "http://192.168.1.10:8096", Mode = GateMode.Open, PathRules = [Rule("/api", GatePathAccess.Public)] }));
        var jelly = await EditAsync("jelly.example.com");
        jelly.PathRules.Add(Rule("/web", GatePathAccess.Public));
        Assert.Null(await Save(jelly));
        // Still public, but a path that needed sign-in no longer does.
        Assert.Null(await Save(new GateAppForm { Host = "wiki.example.com", BackendUrl = "http://192.168.1.10:3000", Mode = GateMode.Paths, PathPrefixes = "/admin, /edit" }));
        var wiki = await EditAsync("wiki.example.com");
        wiki.PathPrefixes = "/edit";
        Assert.Null(await Save(wiki));
        // A spelling nothing names can open too: sign-in paths ignore case and rules don't, so dropping the /api sign-in
        // path opens /API even though /api itself stays public under its rule.
        Assert.Null(await Save(new GateAppForm
        {
            Host = "notes.example.com", BackendUrl = "http://192.168.1.10:3001", Mode = GateMode.Paths, PathPrefixes = "/api, /login",
            PathRules = [Rule("/api", GatePathAccess.Public)],
        }));
        var notes = await EditAsync("notes.example.com");
        notes.PathPrefixes = "/login";
        Assert.Null(await Save(notes));
        // A mixed spelling matches no exact public rule: removing the case-insensitive sign-in path opens it too.
        Assert.Null(await Save(new GateAppForm
        {
            Host = "mixed.example.com", BackendUrl = "http://192.168.1.10:3002", Mode = GateMode.Paths, PathPrefixes = "/api/data, /login",
            PathRules = [Rule("/api/data", GatePathAccess.Public), Rule("/API", GatePathAccess.Public)],
        }));
        var mixed = await EditAsync("mixed.example.com");
        mixed.PathPrefixes = "/login";
        Assert.Null(await Save(mixed));
        Assert.Null(await Save(new GateAppForm
        {
            Host = "secret.example.com", BackendUrl = "http://192.168.1.10:3003", Mode = GateMode.Paths, PathPrefixes = "/hooks, /login",
            PathRules = [Rule("/hooks/plexToken=abc123", GatePathAccess.Public)],
        }));
        var secret = await EditAsync("secret.example.com");
        secret.PathPrefixes = "/login";
        Assert.Null(await Save(secret));

        var made = await QueryAsync(factory, db => db.AuditLog.AsNoTracking().Where(a => a.Action.StartsWith(GateAdmin.PublicAction)).OrderBy(a => a.Id)
            .Select(a => new { a.Action, a.Detail }).ToListAsync(Cancel));
        Assert.Equal(
            [
                GateAdmin.PublicPathsAction, GateAdmin.PublicPathsAction, GateAdmin.PublicPathsAction, GateAdmin.PublicPathsAction, GateAdmin.PublicPathsAction,
                GateAdmin.PublicAction, GateAdmin.PublicAction, GateAdmin.PublicPathsAction,
                GateAdmin.PublicAction, GateAdmin.PublicPathsAction, GateAdmin.PublicAction, GateAdmin.PublicPathsAction,
                GateAdmin.PublicAction, GateAdmin.PublicPathsAction,
            ],
            made.Select(a => a.Action));
        const string Open = "made public, open without signing in to HomePort";
        Assert.Equal($"Gated app {vault.Id} 'vault.example.com': 2 paths {Open}: /api, /share", made[0].Detail);
        Assert.EndsWith($"1 path {Open}: /admin", made[1].Detail, StringComparison.Ordinal);
        Assert.EndsWith($"4 paths {Open}: /api, /share, /admin and 1 more", made[2].Detail, StringComparison.Ordinal);
        Assert.EndsWith($"1 path {Open}: /Share", made[3].Detail, StringComparison.Ordinal);
        Assert.EndsWith($"'vault.example.com': 1 path {Open}", made[4].Detail, StringComparison.Ordinal);
        Assert.EndsWith($"'wiki.example.com': 1 path {Open}: /admin", made[7].Detail, StringComparison.Ordinal);
        Assert.EndsWith($"'notes.example.com': 1 path {Open}: /API", made[9].Detail, StringComparison.Ordinal);
        Assert.EndsWith($"'mixed.example.com': 1 path {Open}: /Api/data", made[11].Detail, StringComparison.Ordinal);
        Assert.EndsWith($"'secret.example.com': 2 paths {Open}: /hooks and 1 more", made[13].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", made[13].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_import_previews_without_changing_anything_then_adds_and_updates_apps_for_admins_only()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("import-admin", GroupLevels.Admin);
        var friend = await factory.AddUserAsync("import-friend", GroupLevels.Guest);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "sonarr.example.com", BackendUrl = "http://192.168.0.9:8989/", Framing = GateFraming.OnlyHomePort, MinGroupId = 0 });
            await db.SaveChangesAsync(Cancel);
        });

        var preview = await QueryAsync(factory, db => GateImport.PreviewAsync(db, caller, TimeProvider.System, options, Example));
        Assert.Empty(preview.Errors);
        Assert.Equal(["Update", "Add", "Add"], preview.Changes.Select(c => c.Action));
        Assert.Contains("upstream: http://192.168.0.20:8989/", preview.Changes[0].Details, StringComparison.Ordinal);
        Assert.Contains("mode: No sign-in at home, sign-in from outside", preview.Changes[0].Details, StringComparison.Ordinal);
        Assert.DoesNotContain("BackendUrl", preview.Changes[0].Details, StringComparison.Ordinal);
        Assert.EndsWith("who gets in now: On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere: Admin → User, signed in", preview.Changes[0].Details, StringComparison.Ordinal);
        // Said as the gate decides it, with the file's LAN networks: any LAN client gets in without signing in, so no group.
        Assert.Equal(
            "Only from home, no sign-in · http://192.168.0.20:8191/ · On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere: refused, even signed in",
            preview.Changes[1].Details);
        // The allow lists are named; Power User needs no mention, since User and every lower number get in anyway.
        Assert.Equal(
            "No sign-in at home, sign-in from outside · http://192.168.0.21/ · On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere: Admin → User, plus import-friend, signed in · " +
            "/admin: Admins only, signed in, even on your LAN · /api: anyone, no sign-in · " +
            "/api in another letter case (/API): on your LAN anyone, no sign-in; elsewhere Admin → User, plus import-friend, signed in · " +
            "Paths with %-escapes, \\, ;, // or a part ending in a dot: Admins only, signed in, even on your LAN",
            preview.Changes[2].Details);
        Assert.NotNull(preview.LanChange);
        Assert.Equal(1, await QueryAsync(factory, db => db.GatedApps.CountAsync(Cancel)));
        Assert.Empty((await QueryAsync(factory, db => new SettingsStore(db, TimeProvider.System).GetAsync<GateSettings>(GateSettings.Section, Cancel))).LanNetworks);

        Assert.Equal(AdminError.NotAuthorized, await RunAsync(factory, async db => (await GateImport.ImportAsync(db, caller with { GroupId = GroupLevels.CoAdmin }, TimeProvider.System, options, Example, Confirmed.Done)).Error));
        Assert.Null(await RunAsync(factory, async db => (await GateImport.ImportAsync(db, caller, TimeProvider.System, options, Example, Confirmed.Done)).Error));

        var apps = await QueryAsync(factory, db => db.GatedApps.AsNoTracking().OrderBy(a => a.Host).ToListAsync(Cancel));
        var vault = apps.Single(a => a.Host == "vault.example.com");
        var sonarr = apps.Single(a => a.Host == "sonarr.example.com");
        Assert.Equal(GateMode.LanOnly, apps.Single(a => a.Host == "flaresolverr.example.com").Mode);
        Assert.Equal(GroupLevels.Admin, apps.Single(a => a.Host == "flaresolverr.example.com").MinGroupId);
        Assert.Equal((GateMode.Lan, GroupLevels.User), (vault.Mode, vault.MinGroupId));
        Assert.Equal([friend.Id], vault.AllowedUserIds);
        Assert.Equal([GroupLevels.PowerUser], vault.AllowedGroupIds);
        Assert.Equal([("/admin", GatePathAccess.SignIn, (int?)0), ("/api", GatePathAccess.Public, null)], vault.PathRules.Select(r => (r.Prefix, r.Access, r.MinGroupId)));
        Assert.Equal(("http://192.168.0.20:8989/", GroupLevels.User, GateFraming.OnlyHomePort), (sonarr.BackendUrl, sonarr.MinGroupId, sonarr.Framing));
        Assert.Equal(["192.168.0.0/24"], (await QueryAsync(factory, db => new SettingsStore(db, TimeProvider.System).GetAsync<GateSettings>(GateSettings.Section, Cancel))).LanNetworks);
        var audit = await QueryAsync(factory, db => db.AuditLog.AsNoTracking().Where(a => a.Action.StartsWith("gate.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Cancel));
        // The new vault app opens /api with a path rule, written for the security alert.
        Assert.Equal(["gate.app.update", "gate.app.create", "gate.app.create", GateAdmin.PublicPathsAction, "gate.import"], audit);

        var again = await QueryAsync(factory, db => GateImport.PreviewAsync(db, caller, TimeProvider.System, options, Example));
        Assert.All(again.Changes, change => Assert.Equal("No change", change.Action));
        Assert.Null(again.LanChange);
    }

    [Theory]
    [InlineData("""{ "apps": [] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upsteam": "http://192.168.0.2/" }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com" }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/", "allowUsers": ["nobody-here"] }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/", "mode": "open" }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/", "paths": [{ "prefix": "/%2fadmin", "access": "public" }] }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/", "paths": [{ "prefix": "/api", "access": "public", "group": 0 }] }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/", "mode": "lan-only" }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/" }, { "host": "X.example.com.", "upstream": "http://192.168.0.3/" }] }""")]
    [InlineData("""{ "format": "homeport-gate/1", "lanNetworks": ["0.0.0.0/0"], "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/" }] }""")]
    public async Task A_file_with_any_problem_imports_nothing(string text)
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("import-bad", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();

        var error = await RunAsync(factory, async db => (await GateImport.ImportAsync(db, caller, TimeProvider.System, options, text, Confirmed.Done)).Error);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error?.Status);
        Assert.Equal(0, await QueryAsync(factory, db => db.GatedApps.CountAsync(Cancel)));
        Assert.False(await QueryAsync(factory, db => db.AuditLog.AnyAsync(a => a.Action.StartsWith("gate."), Cancel)));
    }

    [Fact]
    public void An_unknown_user_name_is_reported_rather_than_read_as_user_0()
    {
        var problems = new List<string>();
        var form = new GateAppForm();

        GateImport.ApplyFields(new GateImportApp { AllowUsers = ["nobody-here", "alice"] }, form, [(5, "alice")], [], problems);

        Assert.Equal(["there is no user \"nobody-here\"."], problems);
        Assert.Equal([5], form.AllowedUserIds);
    }

    [Fact]
    public void A_typo_is_reported_by_where_it_is_without_naming_dotnet_types()
    {
        var (_, error) = GateImport.Read("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upsteam": "http://192.168.0.2/" }] }""");

        Assert.Contains("$.apps[0].upsteam", error, StringComparison.Ordinal);
        Assert.DoesNotContain("HomePort.", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [null] }""", "apps[0]")]
    [InlineData("""{ "format": "homeport-gate/1", "lanNetworks": ["192.168.0.0/24", null], "apps": [] }""", "lanNetworks[1]")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "paths": [null] }] }""", "apps[0].paths[0]")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "a.example.com" }, { "host": "x.example.com", "lanNetworks": [null] }] }""", "apps[1].lanNetworks[0]")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "allowUsers": [null] }] }""", "apps[0].allowUsers[0]")]
    [InlineData("""{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "signInPaths": [null] }] }""", "apps[0].signInPaths[0]")]
    public async Task Null_entries_are_refused_by_where_they_are(string text, string where)
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("import-null", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);

        var (file, error) = GateImport.Read(text);
        var plan = await QueryAsync(factory, db => GateImport.PreviewAsync(db, caller, TimeProvider.System, factory.Services.GetRequiredService<HomePortOptions>(), text));

        Assert.Null(file);
        Assert.StartsWith(where + " is null", error, StringComparison.Ordinal);
        Assert.Equal(error, Assert.Single(plan.Errors));
    }

    [Fact]
    public void Pasted_rules_stay_well_under_the_live_connections_message_limit_and_bigger_files_are_uploaded()
    {
        // Worst case a character is sent as a 6-byte escape; leave room for the rest of the event message.
        Assert.True(GateImport.MaxPasteLength * 6 <= HomePort.Web.Components.UiSetup.MaxReceiveMessageBytes * 3 / 4);
        Assert.True(GateImport.MaxLength > HomePort.Web.Components.UiSetup.MaxReceiveMessageBytes);
    }

    [Fact]
    public void Picking_another_file_stops_the_previous_preview_from_being_applied_until_it_has_been_read_and_previewed()
    {
        var plan = new GateImportPlan([new GateImportChange("a.example.com", "Add", string.Empty)], null, []);
        var draft = new HomePort.Web.Components.Admin.GateImportDraft();
        draft.StartUpload();
        draft.FinishUpload("a.json", "file A");
        draft.Done();
        draft.FinishPreview(draft.StartPreview(), plan);
        draft.Done();
        Assert.True(draft.CanApply);

        draft.StartUpload();

        Assert.True(draft.Busy);
        Assert.False(draft.CanApply);
        Assert.False(draft.CanPreview);
        Assert.Null(draft.Plan);
        Assert.Null(draft.StartApply());

        draft.FinishUpload("b.json", "file B");
        draft.Done();
        Assert.Equal("file B", draft.Source);
        Assert.False(draft.CanApply);
        Assert.True(draft.CanPreview);

        draft.FinishPreview(draft.StartPreview(), plan);
        draft.Done();
        Assert.Equal("file B", draft.StartApply());
    }

    [Fact]
    public async Task A_file_too_big_for_the_drop_zone_drops_the_previewed_file_so_it_cant_be_applied()
    {
        var plan = new GateImportPlan([new GateImportChange("a.example.com", "Add", string.Empty)], null, []);
        var draft = new HomePort.Web.Components.Admin.GateImportDraft();
        draft.StartUpload();
        draft.FinishUpload("a.json", "file A");
        draft.Done();
        draft.FinishPreview(draft.StartPreview(), plan);
        draft.Done();
        Assert.True(draft.CanApply);

        // What GateImportPanel wires up: the drop zone refuses file B (over MaxBytes) and says so instead of handing it on.
        var changed = new List<string>();
        string? rejected = null;
        var receiver = new object();
#pragma warning disable BL0005 // Set like the renderer would, to call the change handler directly.
        var zone = new OwnWaters.UI.Controls.DropZone
        {
            Id = "gate-import-file",
            What = "a gate rules file",
            MaxBytes = 10,
            OnChange = EventCallback.Factory.Create<InputFileChangeEventArgs>(receiver, e => changed.Add(e.File.Name)),
            OnRejected = EventCallback.Factory.Create<string>(receiver, problem =>
            {
                rejected = problem;
                draft.Reject();
            }),
        };
#pragma warning restore BL0005

        await ChooseAsync(zone, new FakeFile("b.json", 11));

        Assert.Empty(changed);
        Assert.StartsWith("b.json is 11 bytes", rejected, StringComparison.Ordinal);
        Assert.False(draft.Busy);
        Assert.Null(draft.FileName);
        Assert.Null(draft.Plan);
        Assert.False(draft.CanApply);
        Assert.Null(draft.StartApply());

        // A file within the limit still goes to OnChange, and a page without OnRejected keeps working.
        await ChooseAsync(zone, new FakeFile("c.json", 10));
#pragma warning disable BL0005
        zone.OnRejected = default;
#pragma warning restore BL0005
        await ChooseAsync(zone, new FakeFile("d.json", 99));
        Assert.Equal(["c.json"], changed);
    }

    /// <summary>What the drop zone's file input calls when somebody picks a file; the library doesn't make it public.</summary>
    private static Task ChooseAsync(OwnWaters.UI.Controls.DropZone zone, IBrowserFile file) =>
        (Task)typeof(OwnWaters.UI.Controls.DropZone)
            .GetMethod("ChangedAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(zone, [new InputFileChangeEventArgs([file])])!;

    private sealed class FakeFile(string name, long size) : IBrowserFile
    {
        public string Name => name;

        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;

        public long Size => size;

        public string ContentType => "application/json";

        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => new MemoryStream(new byte[size]);
    }

    [Fact]
    public void A_failed_upload_leaves_nothing_to_apply_and_editing_after_a_preview_needs_a_new_one()
    {
        var plan = new GateImportPlan([new GateImportChange("a.example.com", "Add", string.Empty)], null, []);
        var draft = new HomePort.Web.Components.Admin.GateImportDraft();
        draft.SetText("pasted");
        draft.FinishPreview(draft.StartPreview(), plan);
        draft.Done();
        draft.SetText("pasted, edited");
        Assert.False(draft.CanApply);

        draft.FinishPreview(draft.StartPreview(), plan);
        draft.Done();
        draft.StartUpload();
        draft.Done();

        Assert.Null(draft.FileName);
        Assert.False(draft.CanApply);
    }

    [Fact]
    public async Task Applying_reports_success_only_when_the_commit_and_the_gate_reload_both_worked()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("import-apply", GroupLevels.Admin);
        await factory.AddUserAsync("import-friend", GroupLevels.Guest);
        (await factory.SignedInClientAsync(admin)).Dispose();
        var session = await QueryAsync(factory, db => db.Sessions.Where(s => s.UserId == admin.Id).Select(s => s.Id).SingleAsync(Cancel));
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, session);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        var reloads = 0;
        Task Reload()
        {
            reloads++;
            return Task.CompletedTask;
        }

        var noSession = await GateImport.ApplyAsync(scopes, caller with { SessionId = "gone" }, TimeProvider.System, options, Reload, Example, Confirmed.Passed);
        var failedReload = await GateImport.ApplyAsync(scopes, caller, TimeProvider.System, options, () => throw new InvalidOperationException("reload"), Example, Confirmed.Passed);
        var savedApps = await QueryAsync(factory, db => db.GatedApps.CountAsync(Cancel));
        await factory.UpdateAsync(db => db.GatedApps.ExecuteDeleteAsync(Cancel));
        var applied = await GateImport.ApplyAsync(scopes, caller, TimeProvider.System, options, Reload, Example, Confirmed.Passed);

        Assert.NotEmpty(noSession.Errors);
        Assert.Contains("saved, but the running gate couldn't load it", Assert.Single(failedReload.Errors), StringComparison.Ordinal);
        Assert.Equal(3, savedApps);
        Assert.Empty(applied.Errors);
        Assert.Equal(1, reloads);
    }

    private static async Task<AdminError?> RunAsync(HomePortFactory factory, Func<HomePortDb, Task<AdminError?>> change)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        return await AdminWrite.RunAsync(db, () => change(db), Cancel);
    }

    private static async Task<T> QueryAsync<T>(HomePortFactory factory, Func<HomePortDb, Task<T>> query)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }
}
