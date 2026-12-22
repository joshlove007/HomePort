using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.Gate;

/// <summary>HomePort with the gate on and a few apps, for <c>/api/v2/gate</c>.</summary>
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
                new GatedApp { Host = "tabapp.example.com", BackendUrl = "http://192.168.0.21:80/", TabId = 77 },
                new GatedApp { Host = "reader.example.com", BackendUrl = "http://192.168.0.23:8989/", MinGroupId = GroupLevels.User },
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
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Fact]
    public async Task A_gate_read_token_reads_but_changes_nothing_and_gate_tokens_are_no_admin_elsewhere()
    {
        var (read, _) = await TokenAsync(ApiTokenScopes.GateRead);
        var (write, _) = await TokenAsync(ApiTokenScopes.GateWrite);
        var id = fixture.Apps["reader.example.com"];

        var apps = await CallAsync(HttpMethod.Get, "/api/v2/gate/apps", read);
        var health = await CallAsync(HttpMethod.Get, "/api/v2/gate/health", read);
        var patch = await CallAsync(HttpMethod.Patch, $"/api/v2/gate/apps/{id}", read, """{ "enabled": true }""");

        Assert.Equal(HttpStatusCode.OK, apps.Status);
        var sonarr = apps.Data.GetProperty("apps").EnumerateArray().Single(app => app.GetProperty("id").GetInt32() == id);
        Assert.Equal("reader.example.com", sonarr.GetProperty("host").GetString());
        Assert.Equal("http://192.168.0.23:8989/", sonarr.GetProperty("upstream").GetString());
        Assert.Equal("gate", sonarr.GetProperty("mode").GetString());
        Assert.True(sonarr.GetProperty("enabled").GetBoolean());
        Assert.StartsWith("Everywhere: ", sonarr.GetProperty("whoGetsIn").GetString(), StringComparison.Ordinal);
        Assert.True(sonarr.GetProperty("health").GetProperty("served").GetBoolean());
        Assert.Matches("^(up|down|unknown)$", sonarr.GetProperty("health").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, sonarr.GetProperty("owner").ValueKind);
        Assert.Contains(health.Data.GetProperty("apps").EnumerateArray(), app => app.GetProperty("id").GetInt32() == id && app.GetProperty("health").GetProperty("served").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, patch.Status);
        foreach (var token in new[] { read, write })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, "/api/v2/config", token)).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, "/api/v2/users", token)).Status);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(HttpMethod.Get, "/api/v2/gate/apps", null)).Status);
    }

    [Fact]
    public async Task An_import_previews_by_default_and_applies_only_when_asked_audited_under_the_tokens_name()
    {
        var (token, name) = await TokenAsync(ApiTokenScopes.GateWrite);
        var host = Unique("imported") + ".example.com";
        var file = $$"""
            { "format": "homeport-gate/1.1", "apps": [{ "host": "{{host}}", "upstream": "http://192.168.0.30:8096", "mode": "open",
              "hostOnlyCookie": true, "activityTimeoutSeconds": 3600, "framing": "allow-homeport" }] }
            """;

        var preview = await CallAsync(HttpMethod.Post, "/api/v2/gate/import", token, file);
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        Assert.False(preview.Data.GetProperty("applied").GetBoolean());
        Assert.Equal("Add", preview.Data.GetProperty("changes")[0].GetProperty("action").GetString());
        Assert.Contains("Anyone can reach it", preview.Data.GetProperty("changes")[0].GetProperty("details").GetString(), StringComparison.Ordinal);
        Assert.False(await Factory.QueryAsync(db => db.GatedApps.AnyAsync(a => a.Host == host, Cancel)));

        var applied = await CallAsync(HttpMethod.Post, "/api/v2/gate/import?preview=false", token, file);
        Assert.Equal(HttpStatusCode.OK, applied.Status);
        Assert.True(applied.Data.GetProperty("applied").GetBoolean());
        var app = await Factory.QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == host, Cancel));
        Assert.Equal((GateMode.Open, true, 3600, GateFraming.AllowHomePort), (app.Mode, app.HostOnlyCookie, app.ActivityTimeoutSeconds, app.Framing));
        Assert.NotNull(Factory.Services.GetRequiredService<GateConfig>().Find(app.Id));
        var audit = await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Username == "API token: " + name).Select(a => a.Action).ToListAsync(Cancel));
        Assert.Equal(["gate.app.create", "gate.import"], audit);

        var broken = await CallAsync(HttpMethod.Post, "/api/v2/gate/import?preview=false", token, """{ "format": "homeport-gate/1", "apps": [{ "host": "x.example.com", "upstream": "http://192.168.0.2/", "injectBar": true }] }""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, broken.Status);
        Assert.Contains("homeport-gate/1.1", broken.Message, StringComparison.Ordinal);
        Assert.False(broken.Data.GetProperty("applied").GetBoolean());
    }

    [Fact]
    public async Task What_the_api_reads_imports_back_as_no_change()
    {
        var (token, _) = await TokenAsync(ApiTokenScopes.GateWrite);
        var host = Unique("roundtrip") + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp
            {
                Host = host, BackendUrl = "http://192.168.0.40:8080/", Mode = GateMode.Lan, MinGroupId = GroupLevels.PowerUser, LanCidrs = ["10.0.0.0/8"],
                HostOnlyCookie = true, Framing = GateFraming.OnlyHomePort, ExtraFrameAncestors = ["https://dash.example.com"], FixHttpRedirects = true,
                InjectBar = true, ForwardCookies = GateCookieForwarding.OnlyNamed, CookieAllowList = ["SonarrAuth", "app_*"],
                ActivityTimeoutSeconds = 1200, ConnectTimeoutSeconds = 20, MaxRequestBodyMegabytes = 4096,
                PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = 0 }],
            });
            await db.SaveChangesAsync(Cancel);
        });
        var id = await Factory.QueryAsync(db => db.GatedApps.Where(a => a.Host == host).Select(a => a.Id).SingleAsync(Cancel));
        var view = (await CallAsync(HttpMethod.Get, $"/api/v2/gate/apps/{id}", token)).Data;

        string[] fields =
        [
            "host", "upstream", "mode", "group", "lanNetworks", "signInPaths", "paths", "acceptAnyCertificate", "allowLocalBackend", "preserveHost",
            "hostOnlyCookie", "framing", "extraFrameAncestors", "fixHttpRedirects", "injectBar", "forwardCookies", "cookieAllowList",
            "activityTimeoutSeconds", "connectTimeoutSeconds", "maxRequestBodyMegabytes", "enabled",
        ];
        var app = string.Join(", ", fields.Select(field => $"\"{field}\": {view.GetProperty(field).GetRawText()}"));
        var preview = await CallAsync(HttpMethod.Post, "/api/v2/gate/import", token, $$"""{ "format": "homeport-gate/1.1", "apps": [{ {{app}} }] }""");

        Assert.Equal(HttpStatusCode.OK, preview.Status);
        Assert.Equal("No change", preview.Data.GetProperty("changes")[0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task A_patch_goes_through_the_editors_checks_and_is_audited_under_the_tokens_name()
    {
        var (token, name) = await TokenAsync(ApiTokenScopes.GateWrite);
        var id = fixture.Apps["sonarr.example.com"];
        var path = $"/api/v2/gate/apps/{id}";

        var tooShort = await CallAsync(HttpMethod.Patch, path, token, """{ "activityTimeoutSeconds": 5 }""");
        var unknown = await CallAsync(HttpMethod.Patch, path, token, """{ "sameOriginConfirmed": true }""");
        var badFraming = await CallAsync(HttpMethod.Patch, path, token, """{ "framing": "everyone" }""");
        var portal = await CallAsync(HttpMethod.Patch, path, token, """{ "host": "portal.example.com" }""");
        var missing = await CallAsync(HttpMethod.Patch, "/api/v2/gate/apps/999999", token, """{ "enabled": true }""");
        var pathMode = await CallAsync(HttpMethod.Patch, $"/api/v2/gate/apps/{fixture.Apps["portal.example.com/jelly"]}", token, """{ "enabled": false }""");
        var tabGroup = await CallAsync(HttpMethod.Patch, $"/api/v2/gate/apps/{fixture.Apps["tabapp.example.com"]}", token, """{ "group": 0 }""");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooShort.Status);
        Assert.Contains("idle timeout", tooShort.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badFraming.Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, portal.Status);
        Assert.Contains("HomePort's own host", portal.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Equal(HttpStatusCode.Forbidden, pathMode.Status);
        Assert.Contains("signed in to HomePort", pathMode.Message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tabGroup.Status);
        Assert.False(await Factory.QueryAsync(db => db.AuditLog.AnyAsync(a => a.Username == "API token: " + name, Cancel)));

        var changed = await CallAsync(HttpMethod.Patch, path, token, """{ "mode": "open", "connectTimeoutSeconds": 15, "cookieAllowList": ["SonarrAuth"], "forwardCookies": "only-named" }""");
        var again = await CallAsync(HttpMethod.Patch, path, token, """{ "mode": "open" }""");

        Assert.Equal(HttpStatusCode.OK, changed.Status);
        Assert.Equal("open", changed.Data.GetProperty("mode").GetString());
        Assert.Equal(15, changed.Data.GetProperty("connectTimeoutSeconds").GetInt32());
        Assert.Equal(GateMode.Open, Factory.Services.GetRequiredService<GateConfig>().Find(id)?.Mode);
        Assert.Equal("No change", again.Message);
        var audit = Assert.Single(await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Username == "API token: " + name).ToListAsync(Cancel)));
        Assert.Equal("gate.app.update", audit.Action);
        Assert.Null(audit.UserId);
        Assert.Contains("Mode (Gate -> Open)", audit.Detail, StringComparison.Ordinal);
        Assert.Contains("ConnectTimeoutSeconds ( -> 15)", audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_are_read_and_saved_with_the_same_checks()
    {
        var (token, name) = await TokenAsync(ApiTokenScopes.GateWrite);

        var bad = await CallAsync(HttpMethod.Put, "/api/v2/gate/settings", token, """{ "lanNetworks": ["0.0.0.0/0"] }""");
        var saved = await CallAsync(HttpMethod.Put, "/api/v2/gate/settings", token, """{ "lanNetworks": ["192.168.7.0/24"] }""");
        var read = await CallAsync(HttpMethod.Get, "/api/v2/gate/settings", token);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.Status);
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.Equal(["192.168.7.0/24"], read.Data.GetProperty("lanNetworks").EnumerateArray().Select(n => n.GetString()));
        Assert.True(read.Data.GetProperty("proxyEnabled").GetBoolean());
        Assert.Equal("not-found", read.Data.GetProperty("unknownHosts").GetString());
        Assert.Single(await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Username == "API token: " + name && a.Action == "gate.proxy").ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Changes_are_rate_limited_per_caller()
    {
        var (token, _) = await TokenAsync(ApiTokenScopes.GateWrite);
        var path = $"/api/v2/gate/apps/{fixture.Apps["sonarr.example.com"]}";
        for (var i = 0; i < GateApiEndpoints.WritesPerMinute; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await CallAsync(HttpMethod.Patch, path, token, "{}")).Status);
        }

        var limited = await CallAsync(HttpMethod.Patch, path, token, "{}");
        var reads = await CallAsync(HttpMethod.Get, path, token);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.Equal(HttpStatusCode.OK, reads.Status);
    }

    [Fact]
    public async Task A_browser_session_may_only_change_the_gate_from_homeports_own_origin()
    {
        var admin = await Factory.AddUserAsync(Unique("gate-api-admin"), GroupLevels.Admin);
        using var client = await Factory.SignedInClientAsync(admin);
        var path = $"/api/v2/gate/apps/{fixture.Apps["sonarr.example.com"]}";

        using var request = new HttpRequestMessage(HttpMethod.Patch, new Uri(path, UriKind.Relative)) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", "https://evil.example.net");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var crossSite = await SendAsync(client, request);
        var read = await GetAsync(client, path);

        Assert.Equal(HttpStatusCode.Unauthorized, crossSite.Status);
        Assert.Equal(HttpStatusCode.OK, read.Status);
    }

    private async Task<(string Token, string Name)> TokenAsync(string scope)
    {
        var owner = await Factory.AddUserAsync(Unique("gate-tok"), GroupLevels.Admin);
        await using var services = Factory.Services.CreateAsyncScope();
        var db = services.ServiceProvider.GetRequiredService<HomePortDb>();
        var name = Unique("agent");
        var (created, error) = await ApiTokenRules.CreateAsync(db, new CurrentUser(owner.Id, owner.Username, owner.GroupId, null), TimeProvider.System, name,
            ApiTokenRules.DefaultDays, [scope], Cancel);
        Assert.Null(error);
        return (created!.Token, name);
    }

    private async Task<CompatResult> CallAsync(HttpMethod method, string path, string? token, string? body = null)
    {
        using var client = Factory.AnonymousClient();
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (token is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        return await SendAsync(client, request);
    }
}
