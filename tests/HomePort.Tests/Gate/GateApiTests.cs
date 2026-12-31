using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.Gate;

/// <summary>HomePort with the gate on and a few apps, for <c>/api/admin/v1/gate</c>.</summary>
public sealed class GateApiFixture : IAsyncLifetime
{
    public HomePortFactory Factory { get; } = new() { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };

    public Dictionary<string, int> Apps { get; } = [];

    public async ValueTask InitializeAsync()
    {
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            await settings.SaveAsync(GateSettings.Section, gate);
            db.GatedApps.AddRange(
                new GatedApp { Host = "sonarr.example.com", BackendUrl = "http://192.168.0.20:8989/", MinGroupId = GroupLevels.User },
                new GatedApp { Host = "reader.example.com", BackendUrl = "http://192.168.0.23:8989/", MinGroupId = GroupLevels.User },
                new GatedApp { Host = "tabapp.example.com", BackendUrl = "http://192.168.0.21/", TabId = 77 },
                new GatedApp { Host = "rigged.example.com", BackendUrl = "http://192.168.0.24/", Owner = ItemOwner.Rigging, OwnerRef = "app-42" },
                new GatedApp { Host = "off.example.com", BackendUrl = "http://192.168.0.25/", Mode = GateMode.Open, Enabled = false },
                new GatedApp { Host = "portal.example.com", PathPrefix = "/jelly", BackendUrl = "http://192.168.0.22:8096/", SameOriginConfirmed = true });
            await db.SaveChangesAsync();
            foreach (var app in await db.GatedApps.ToListAsync())
            {
                Apps[app.Host + app.PathPrefix] = app.Id;
            }
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
}

public sealed class GateApiTests(GateApiFixture fixture) : IClassFixture<GateApiFixture>
{
    private const string Base = "/api/admin/v1/gate";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Fact]
    public async Task A_gate_read_token_reads_apps_with_health_and_owner_but_changes_nothing()
    {
        var (read, _) = await AgentAsync(AgentScopes.GateRead);
        var id = fixture.Apps["reader.example.com"];

        using var apps = await SendAsync(HttpMethod.Get, "/apps", read);
        using var one = await SendAsync(HttpMethod.Get, $"/apps/{id}", read);
        using var health = await SendAsync(HttpMethod.Get, "/health", read);
        using var patch = await SendAsync(HttpMethod.Patch, $"/apps/{id}", read, """{ "enabled": true }""");
        using var other = await SendAsync(HttpMethod.Get, "/api/admin/v1/tokens", read, absolute: true);
        using var oldRoute = await SendAsync(HttpMethod.Get, "/api/v2/gate/apps", read, absolute: true);
        using var anonymous = await SendAsync(HttpMethod.Get, "/apps", null);

        Assert.Equal(HttpStatusCode.OK, apps.StatusCode);
        var list = JsonElement.Parse(await apps.Content.ReadAsStringAsync(Cancel)).GetProperty("items");
        var reader = list.EnumerateArray().Single(app => app.GetProperty("id").GetInt32() == id);
        Assert.Equal("reader.example.com", reader.GetProperty("host").GetString());
        Assert.Equal("http://192.168.0.23:8989/", reader.GetProperty("upstream").GetString());
        Assert.Equal("gate", reader.GetProperty("mode").GetString());
        Assert.True(reader.GetProperty("enabled").GetBoolean());
        Assert.StartsWith("Everywhere: ", reader.GetProperty("whoGetsIn").GetString(), StringComparison.Ordinal);
        Assert.Equal("homeport", reader.GetProperty("owner").GetString());
        Assert.True(reader.GetProperty("health").GetProperty("served").GetBoolean());
        Assert.Matches("^(up|down|unknown)$", reader.GetProperty("health").GetProperty("status").GetString());
        var rigged = list.EnumerateArray().Single(app => app.GetProperty("host").GetString() == "rigged.example.com");
        Assert.Equal(("rigging", "app-42"), (rigged.GetProperty("owner").GetString(), rigged.GetProperty("ownerRef").GetString()));
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.NotNull(one.Headers.ETag);
        Assert.Contains(JsonElement.Parse(await health.Content.ReadAsStringAsync(Cancel)).GetProperty("items").EnumerateArray(),
            app => app.GetProperty("id").GetInt32() == id);
        Assert.Equal(HttpStatusCode.Forbidden, patch.StatusCode);
        Assert.Equal("auth.scope", await CodeAsync(patch));
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, oldRoute.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task An_import_previews_by_default_and_new_apps_need_admin_high()
    {
        var (write, _) = await AgentAsync(AgentScopes.GateWrite);
        var (high, highId) = await RawTokenAsync(AgentScopes.GateWrite, AgentScopes.AdminHigh);
        var host = Unique("imported") + ".example.com";
        var file = $$"""
            { "format": "homeport-gate/1.1", "apps": [{ "host": "{{host}}", "upstream": "http://192.168.0.30:8096", "mode": "open",
              "hostOnlyCookie": true, "activityTimeoutSeconds": 3600, "framing": "allow-homeport" }] }
            """;

        using var preview = await SendAsync(HttpMethod.Post, "/import", write, file);
        var previewBody = JsonElement.Parse(await preview.Content.ReadAsStringAsync(Cancel));
        using var refused = await SendAsync(HttpMethod.Post, "/import?preview=false", write, file);

        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.False(previewBody.GetProperty("applied").GetBoolean());
        Assert.True(previewBody.GetProperty("highRisk").GetBoolean());
        Assert.Equal("Add", previewBody.GetProperty("changes")[0].GetProperty("action").GetString());
        Assert.Contains("Anyone can reach it", previewBody.GetProperty("changes")[0].GetProperty("details").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(refused));
        Assert.False(await Factory.QueryAsync(db => db.GatedApps.AnyAsync(a => a.Host == host, Cancel)));

        using var applied = await SendAsync(HttpMethod.Post, "/import?preview=false", high, file, idempotencyKey: "gate-" + host);
        using var replay = await SendAsync(HttpMethod.Post, "/import?preview=false", high, file, idempotencyKey: "gate-" + host);

        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.True(JsonElement.Parse(await applied.Content.ReadAsStringAsync(Cancel)).GetProperty("applied").GetBoolean());
        Assert.Equal("true", replay.Headers.GetValues(Idempotency.ReplayedHeader).Single());
        var app = await Factory.QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == host, Cancel));
        Assert.Equal((GateMode.Open, true, 3600, GateFraming.AllowHomePort, ItemOwner.HomePort), (app.Mode, app.HostOnlyCookie, app.ActivityTimeoutSeconds, app.Framing, app.Owner));
        Assert.NotNull(Factory.Services.GetRequiredService<GateConfig>().Find(app.Id));
        var audit = await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{highId}").Select(a => a.Action).ToListAsync(Cancel));
        // A new app with no sign-in is also written as made public, which the security alerts read.
        Assert.Equal(["gate.app.create", GateAdmin.PublicAction, "gate.import"], audit);

        using var huge = await SendAsync(HttpMethod.Post, "/import", high, new string(' ', (int)GateApiEndpoints.MaxImportBytes + 1), idempotencyKey: "huge-" + host);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, huge.StatusCode);
        Assert.Equal("request.too-large", await CodeAsync(huge));

        using var oldFormat = await SendAsync(HttpMethod.Post, "/import?preview=false", high,
            """{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/", "injectBar": true }] }""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, oldFormat.StatusCode);
        Assert.Contains("homeport-gate/1.1", (await ProblemAsync(oldFormat)).GetProperty("title").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_api_reads_imports_back_as_no_change()
    {
        var (token, _) = await AgentAsync(AgentScopes.GateRead, AgentScopes.GateWrite);
        var host = Unique("roundtrip") + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp
            {
                Host = host, BackendUrl = "http://192.168.0.40:8080/", Mode = GateMode.Lan, MinGroupId = GroupLevels.PowerUser, LanCidrs = ["10.0.0.0/8"],
                HostOnlyCookie = true, Framing = GateFraming.OnlyHomePort, ExtraFrameAncestors = ["https://dash.example.com"], FixHttpRedirects = true, ShowOnStartPage = true,
                InjectBar = true, ForwardCookies = GateCookieForwarding.OnlyNamed, CookieAllowList = ["SonarrAuth", "app_*"],
                ActivityTimeoutSeconds = 1200, ConnectTimeoutSeconds = 20, MaxRequestBodyMegabytes = 4096,
                PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = 0 }],
            });
            await db.SaveChangesAsync(Cancel);
        });
        var id = await Factory.QueryAsync(db => db.GatedApps.Where(a => a.Host == host).Select(a => a.Id).SingleAsync(Cancel));
        using var read = await SendAsync(HttpMethod.Get, $"/apps/{id}", token);
        var view = JsonElement.Parse(await read.Content.ReadAsStringAsync(Cancel));

        string[] fields =
        [
            "host", "upstream", "mode", "group", "lanNetworks", "signInPaths", "paths", "acceptAnyCertificate", "allowLocalBackend", "preserveHost",
            "hostOnlyCookie", "framing", "extraFrameAncestors", "fixHttpRedirects", "injectBar", "forwardCookies", "cookieAllowList",
            "activityTimeoutSeconds", "connectTimeoutSeconds", "maxRequestBodyMegabytes", "enabled", "showOnStartPage",
        ];
        var app = string.Join(", ", fields.Select(field => $"\"{field}\": {view.GetProperty(field).GetRawText()}"));
        using var preview = await SendAsync(HttpMethod.Post, "/import", token, $$"""{ "format": "homeport-gate/1.1", "apps": [{ {{app}} }] }""");
        var body = JsonElement.Parse(await preview.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("No change", body.GetProperty("changes")[0].GetProperty("action").GetString());
        Assert.False(body.GetProperty("highRisk").GetBoolean());
    }

    [Fact]
    public async Task A_patch_goes_through_the_editors_checks_and_who_gets_in_needs_admin_high()
    {
        var (write, writeId) = await AgentAsync(AgentScopes.GateWrite, AgentScopes.GateRead);
        var (high, highId) = await RawTokenAsync(AgentScopes.GateWrite, AgentScopes.GateRead, AgentScopes.AdminHigh);
        var id = fixture.Apps["sonarr.example.com"];
        var path = $"/apps/{id}";

        using var tooShort = await SendAsync(HttpMethod.Patch, path, write, """{ "activityTimeoutSeconds": 5 }""");
        using var unknown = await SendAsync(HttpMethod.Patch, path, write, """{ "sameOriginConfirmed": true }""");
        using var badFraming = await SendAsync(HttpMethod.Patch, path, write, """{ "framing": "everyone" }""");
        using var portal = await SendAsync(HttpMethod.Patch, path, write, """{ "host": "portal.example.com" }""");
        using var missing = await SendAsync(HttpMethod.Patch, "/apps/999999", write, """{ "enabled": true }""");
        using var pathMode = await SendAsync(HttpMethod.Patch, $"/apps/{fixture.Apps["portal.example.com/jelly"]}", write, """{ "enabled": false }""");
        using var tabGroup = await SendAsync(HttpMethod.Patch, $"/apps/{fixture.Apps["tabapp.example.com"]}", write, """{ "group": 0 }""");
        using var widen = await SendAsync(HttpMethod.Patch, path, write, """{ "mode": "open" }""");
        using var retarget = await SendAsync(HttpMethod.Patch, path, write, """{ "upstream": "http://192.168.0.1/" }""");
        using var otherHost = await SendAsync(HttpMethod.Patch, path, write, """{ "preserveHost": false }""");
        using var turnOn = await SendAsync(HttpMethod.Patch, $"/apps/{fixture.Apps["off.example.com"]}", write, """{ "enabled": true }""");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooShort.StatusCode);
        Assert.Contains("idle timeout", (await ProblemAsync(tooShort)).GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badFraming.StatusCode);
        Assert.True((await ProblemAsync(badFraming)).GetProperty("errors").TryGetProperty("body", out _));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, portal.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, pathMode.StatusCode);
        Assert.Equal("gate.path-mode", await CodeAsync(pathMode));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tabGroup.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, widen.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(widen));
        Assert.Equal("auth.high-risk", await CodeAsync(retarget));
        Assert.Equal("auth.high-risk", await CodeAsync(otherHost));
        Assert.Equal("auth.high-risk", await CodeAsync(turnOn));
        Assert.False(await Factory.QueryAsync(db => db.AuditLog.AnyAsync(a => a.Via == $"api:{writeId}" && a.Action.StartsWith("gate."), Cancel)));

        using var timeouts = await SendAsync(HttpMethod.Patch, path, write, """{ "connectTimeoutSeconds": 15, "maxRequestBodyMegabytes": 2048 }""");
        var etag = timeouts.Headers.ETag!.Tag;
        using var stale = await SendAsync(HttpMethod.Patch, path, high, """{ "mode": "open" }""", ifMatch: "\"stale\"");
        using var opened = await SendAsync(HttpMethod.Patch, path, high, """{ "mode": "open" }""", ifMatch: etag);
        using var again = await SendAsync(HttpMethod.Patch, path, high, """{ "mode": "open" }""");

        Assert.Equal(HttpStatusCode.OK, timeouts.StatusCode);
        Assert.Equal(15, JsonElement.Parse(await timeouts.Content.ReadAsStringAsync(Cancel)).GetProperty("app").GetProperty("connectTimeoutSeconds").GetInt32());
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        Assert.Equal(GateMode.Open, Factory.Services.GetRequiredService<GateConfig>().Find(id)?.Mode);
        Assert.Equal("No change", JsonElement.Parse(await again.Content.ReadAsStringAsync(Cancel)).GetProperty("message").GetString());
        var audit = Assert.Single(await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{writeId}" && a.Action.StartsWith("gate.")).ToListAsync(Cancel)));
        Assert.Equal("gate.app.update", audit.Action);
        Assert.Contains("ConnectTimeoutSeconds ( -> 15)", audit.Detail, StringComparison.Ordinal);
        // Opening it to everyone is written as made public once, for the security alert; the repeat changed nothing.
        var madePublic = Assert.Single(await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{highId}" && a.Action == GateAdmin.PublicAction).ToListAsync(Cancel)));
        Assert.StartsWith($"Gated app {id} 'sonarr.example.com':", madePublic.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_limited_to_rigging_only_changes_riggings_apps()
    {
        var (rigging, _) = await ServiceTokenAsync("rigging", AgentScopes.GateRead, AgentScopes.GateWrite);
        var homePortApp = $"/apps/{fixture.Apps["reader.example.com"]}";

        using var notYours = await SendAsync(HttpMethod.Patch, homePortApp, rigging, """{ "activityTimeoutSeconds": 300 }""");
        using var own = await SendAsync(HttpMethod.Patch, $"/apps/{fixture.Apps["rigged.example.com"]}", rigging, """{ "activityTimeoutSeconds": 300 }""");
        using var import = await SendAsync(HttpMethod.Post, "/import", rigging,
            """{ "format": "homeport-gate/1.1", "apps": [{ "host": "reader.example.com", "activityTimeoutSeconds": 300 }] }""");

        Assert.Equal(HttpStatusCode.Forbidden, notYours.StatusCode);
        Assert.Equal("owner.not-yours", await CodeAsync(notYours));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, import.StatusCode);
        Assert.Equal("owner.not-yours", await CodeAsync(import));
    }

    [Fact]
    public async Task A_patch_that_opens_paths_is_written_once_and_a_lan_list_that_covers_too_much_is_refused()
    {
        var (high, highId) = await RawTokenAsync(AgentScopes.GateWrite, AgentScopes.GateRead, AgentScopes.AdminHigh);
        var host = Unique("paths") + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = host, BackendUrl = "http://192.168.0.41:8080/", Mode = GateMode.Lan, LanCidrs = ["192.168.0.0/24"] });
            await db.SaveChangesAsync(Cancel);
        });
        var path = $"/apps/{await Factory.QueryAsync(db => db.GatedApps.Where(a => a.Host == host).Select(a => a.Id).SingleAsync(Cancel))}";

        using var wide = await SendAsync(HttpMethod.Patch, path, high, """{ "lanNetworks": ["192.168.0.0/24", "0.0.0.0/1"] }""");
        using var opened = await SendAsync(HttpMethod.Patch, path, high, """{ "paths": [{ "prefix": "/api", "access": "public" }, { "prefix": "/share", "access": "public" }] }""");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, wide.StatusCode);
        Assert.Contains("LAN lists are for your own networks", (await ProblemAsync(wide)).GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var entry = Assert.Single(await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{highId}" && a.Action == GateAdmin.PublicPathsAction).ToListAsync(Cancel)));
        Assert.Contains($"'{host}': 2 paths made public, open without signing in to HomePort: /api, /share", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_need_admin_high_and_go_through_the_same_checks()
    {
        var (write, _) = await AgentAsync(AgentScopes.GateRead, AgentScopes.GateWrite);
        var (high, highId) = await RawTokenAsync(AgentScopes.GateRead, AgentScopes.GateWrite, AgentScopes.AdminHigh);

        using var refused = await SendAsync(HttpMethod.Put, "/settings", write, """{ "lanNetworks": ["192.168.7.0/24"] }""");
        using var bad = await SendAsync(HttpMethod.Put, "/settings", high, """{ "lanNetworks": ["0.0.0.0/0"] }""");
        using var wide = await SendAsync(HttpMethod.Put, "/settings", high, """{ "lanNetworks": ["192.168.7.0/24", "128.0.0.0/1"] }""");
        using var saved = await SendAsync(HttpMethod.Put, "/settings", high, """{ "lanNetworks": ["192.168.7.0/24"] }""");
        using var read = await SendAsync(HttpMethod.Get, "/settings", write);
        var settings = JsonElement.Parse(await read.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(refused));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wide.StatusCode);
        Assert.Contains("LAN lists are for your own networks", (await ProblemAsync(wide)).GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.NotNull(read.Headers.ETag);
        Assert.Equal(["192.168.7.0/24"], settings.GetProperty("lanNetworks").EnumerateArray().Select(n => n.GetString()));
        Assert.True(settings.GetProperty("proxyEnabled").GetBoolean());
        Assert.Equal("not-found", settings.GetProperty("unknownHosts").GetString());
        Assert.Single(await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{highId}" && a.Action == "gate.proxy").ToListAsync(Cancel)));
    }

    private async Task<(string Token, int Id)> AgentAsync(params string[] scopes)
    {
        var owner = await Factory.AddUserAsync(Unique("gate-admin"), GroupLevels.Admin);
        return await AdminApi.AdminApiTests.TokenAsync(Factory, owner, ApiToken.KindAgent, scopes);
    }

    private async Task<(string Token, int Id)> ServiceTokenAsync(string owns, params string[] scopes)
    {
        var owner = await Factory.AddUserAsync(Unique("gate-admin"), GroupLevels.Admin);
        await using var scope = Factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, owner.GroupId, null));
        var (created, error) = await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest(null, ApiTokensAdmin.ServiceDefaultDays, scopes)
        {
            Kind = ApiToken.KindService,
            AgentName = "Rigging on nas",
            OwnerScope = owns,
        }, Cancel);
        Assert.Null(error);
        return (created!.Token, created.Id);
    }

    /// <summary>A token with <c>admin:high</c>, which is only ever made with a two-factor code, so it's written straight to the database.</summary>
    private async Task<(string Token, int Id)> RawTokenAsync(params string[] scopes)
    {
        var owner = await Factory.AddUserAsync(Unique("gate-admin"), GroupLevels.Admin);
        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = "high", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
            Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
        };
        await Factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return (token, row.Id);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? token, string? body = null, bool absolute = false, string? ifMatch = null, string? idempotencyKey = null)
    {
        using var client = Factory.AnonymousClient();
        using var request = AdminApi.AdminApiTests.Request(method, absolute ? path : Base + path, token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(ifMatch));
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response) => await AdminApi.AdminApiTests.ProblemAsync(response);

    private static async Task<string?> CodeAsync(HttpResponseMessage response) => (await ProblemAsync(response)).GetProperty("code").GetString();
}
