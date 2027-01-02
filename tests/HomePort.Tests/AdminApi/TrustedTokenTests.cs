using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Tests.Gate;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>
/// "Apply without approval" (<see cref="ApiTokenTrust"/>): Rigging's service token changes its own apps and tabs
/// directly once an Admin turns it on with their code, and still nothing that reaches past them.
/// </summary>
public sealed class TrustedTokenTests(GateApiFixture fixture) : IClassFixture<GateApiFixture>
{
    private const string Base = "/api/admin/v1";
    private const string Secret = "JBSWY3DPEHPK3PXP";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Fact]
    public async Task Only_riggings_tokens_admin_turns_it_on_with_a_fresh_code_and_any_admin_turns_it_off()
    {
        var owner = await Factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var other = await Factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var (_, id) = await ServiceTokenAsync(owner, "rigging", AgentScopes.Read, AgentScopes.ConfigPlan);
        var (_, readOnly) = await ServiceTokenAsync(owner, "rigging", AgentScopes.Read);
        var (_, external) = await ServiceTokenAsync(owner, "external", AgentScopes.Read, AgentScopes.ConfigPlan);

        Assert.Equal("token.trust-needs-2fa", await SetAsync(owner, id, true, "000000"));
        await SetTotpAsync(owner);
        await SetTotpAsync(other);
        Assert.Equal("token.trust-code", await SetAsync(owner, id, true, WrongCode()));
        Assert.Equal("token.trust-owner", await SetAsync(other, id, true, Code()));
        Assert.Equal("token.trust-ineligible", await SetAsync(owner, readOnly, true, Code()));
        Assert.Equal("token.trust-ineligible", await SetAsync(owner, external, true, Code()));
        Assert.Null(await SinceAsync(id));

        Assert.Null(await SetAsync(owner, id, true, Code()));
        Assert.NotNull(await SinceAsync(id));
        Assert.Null(await SetAsync(other, id, false, null));
        Assert.Null(await SinceAsync(id));
        Assert.Equal([ApiTokenTrust.OnAction, ApiTokenTrust.OffAction], await Factory.QueryAsync(db => db.AuditLog.AsNoTracking()
            .Where(a => a.Detail!.StartsWith($"API token {id} ") && a.Action.StartsWith("apitoken.trust"))
            .OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Cancel)));
    }

    [Fact]
    public async Task A_trusted_token_wires_an_app_without_approval_and_each_change_is_marked()
    {
        var (token, id) = await WiringTokenAsync(trusted: false);
        var host = Unique("wired") + ".example.com";
        var file = Import(host, """ "mode": "open" """);
        var tabName = Unique("Wired");
        var tab = $$"""{ "name": "{{tabName}}", "url": "https://{{host}}/", "image": "plugins/images/tabs/x.png", "group": "User" }""";

        using var refusedImport = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, file);
        using var refusedTab = await SendAsync(HttpMethod.Post, "/tabs", token, tab);
        Assert.Equal("auth.high-risk", await CodeAsync(refusedImport));
        Assert.Equal("auth.scope", await CodeAsync(refusedTab));

        await TrustAsync(id);
        using var imported = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, file);
        var app = await Factory.QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == host, Cancel));
        using var repointed = await SendAsync(HttpMethod.Patch, $"/gate/apps/{app.Id}", token, """{ "upstream": "http://192.168.0.31:80" }""");
        using var created = await SendAsync(HttpMethod.Post, "/tabs", token, tab);
        var tabId = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt32();
        using var wider = await SendAsync(HttpMethod.Patch, $"/tabs/{tabId}", token, """{ "group": "Guest" }""");
        using var tabGone = await SendAsync(HttpMethod.Delete, $"/tabs/{tabId}", token);
        using var appGone = await SendAsync(HttpMethod.Delete, $"/gate/apps/{app.Id}", token);

        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.NoContent],
            [imported.StatusCode, repointed.StatusCode, created.StatusCode, wider.StatusCode, tabGone.StatusCode, appGone.StatusCode]);
        Assert.Equal(ItemOwner.Rigging, app.Owner);
        var marked = await Factory.QueryAsync(db => db.AuditLog.AsNoTracking()
            .Where(a => a.Via == $"api:{id}" && a.Action == ApiTokenTrust.AppliedAction).Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Equal(6, marked.Count);
    }

    [Fact]
    public async Task A_trusted_token_still_needs_approval_for_what_reaches_past_its_own_apps()
    {
        var (token, id) = await WiringTokenAsync(trusted: true);
        var other = fixture.Apps["reader.example.com"];

        using var lan = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token,
            """{ "format": "homeport-gate/1.1", "lanNetworks": ["192.168.9.0/24"], "apps": [] }""");
        // An Admin gave this app HomePort's cookie: pointing it elsewhere would hand that somewhere new.
        var cookieHost = Unique("cookie") + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = cookieHost, BackendUrl = "http://192.168.0.26/", Owner = ItemOwner.Rigging, PassPortalCookies = true });
            await db.SaveChangesAsync(Cancel);
        });
        var cookieId = await Factory.QueryAsync(db => db.GatedApps.Where(a => a.Host == cookieHost).Select(a => a.Id).SingleAsync(Cancel));
        using var cookie = await SendAsync(HttpMethod.Patch, $"/gate/apps/{cookieId}", token, """{ "upstream": "http://192.168.0.27:80" }""");
        using var cookieImport = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token,
            Import(cookieHost, """ "mode": "open" """));
        using var local = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token,
            Import(Unique("local") + ".example.com", """ "allowLocalBackend": true """, "http://127.0.0.1:8080"));
        // A host one of HomePort's own tabs opens isn't free for the taking, new or renamed.
        var taken = Unique("taken") + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = taken, Url = $"https://{taken}/" });
            await db.SaveChangesAsync(Cancel);
        });
        using var claimed = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, Import(taken, """ "mode": "open" """));
        using var renamed = await SendAsync(HttpMethod.Patch, $"/gate/apps/{fixture.Apps["rigged.example.com"]}", token, $$"""{ "host": "{{taken}}" }""");
        // Nor are the names a proxy calls HomePort by, forward-auth hosts, or other domains.
        var listed = Unique("listed") + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, Cancel);
            gate.Hosts.Add(listed);
            gate.Hosts.Add("*.lab.example.com");
            await settings.SaveAsync(GateSettings.Section, gate, Cancel);
        });
        var elsewhere = new List<HttpStatusCode>();
        foreach (var host in new[] { "homeport", "127.0.0.1", listed, "a.lab.example.com", "x.other.test" })
        {
            using var response = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, Import(host, """ "mode": "open" """));
            elsewhere.Add(response.StatusCode);
        }

        Assert.All(elsewhere, status => Assert.Equal(HttpStatusCode.Forbidden, status));
        using var settings = await SendAsync(HttpMethod.Put, "/gate/settings", token, """{ "proxyEnabled": false }""");
        using var theirs = await SendAsync(HttpMethod.Patch, $"/gate/apps/{other}", token, """{ "enabled": false }""");
        using var announcement = await SendAsync(HttpMethod.Post, "/announcements", token, """{ "title": "x", "text": "y" }""");

        foreach (var response in new[] { lan, cookie, cookieImport, local, claimed, renamed, settings })
        {
            Assert.Equal("auth.high-risk", await CodeAsync(response));
        }

        Assert.Equal("owner.not-yours", await CodeAsync(theirs));
        Assert.Equal("auth.scope", await CodeAsync(announcement));
        Assert.False(await Factory.QueryAsync(db => db.AuditLog.AnyAsync(a => a.Via == $"api:{id}" && a.Action == ApiTokenTrust.AppliedAction, Cancel)));
    }

    [Fact]
    public async Task A_trusted_token_needs_approval_where_more_hangs_on_a_name_or_a_tab()
    {
        var (token, id) = await WiringTokenAsync(trusted: true);
        var (forwardAuth, jellyfin, paired) = (Unique("fa") + ".example.com", Unique("jf") + ".example.com", Unique("dock") + ".example.com");
        var tabName = Unique("paired");
        var categoryId = 0;
        var pairedTab = 0;
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, Cancel);
            gate.Hosts.Add(forwardAuth);
            await settings.SaveAsync(GateSettings.Section, gate, Cancel);
            var sso = await settings.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, Cancel);
            sso.PublicUrl = $"https://{jellyfin}";
            await settings.SaveAsync(JellyfinSsoSettings.Section, sso, Cancel);
            var apps = new[] { forwardAuth, jellyfin, paired }
                .Select(host => new GatedApp { Host = host, BackendUrl = "http://192.168.0.28/", Owner = ItemOwner.Rigging }).ToList();
            db.GatedApps.AddRange(apps);
            var tab = new Tab { Name = tabName, Url = $"https://{paired}/", Owner = ItemOwner.Rigging, Enabled = true };
            var category = new Category { CategoryId = 9100, Name = Unique("cat"), Owner = ItemOwner.Rigging };
            db.Tabs.AddRange(tab, new Tab { Name = Unique("mine"), Url = "https://{username}-home.example.com/", CategoryId = 9100 });
            db.Categories.Add(category);
            await db.SaveChangesAsync(Cancel);
            (categoryId, pairedTab) = (category.Id, tab.Id);
            await settings.SaveAsync(DockApps.Section, new DockApps { Apps = { [tab.Id] = new DockApp { Origin = $"https://{paired}" } } }, Cancel);
        });

        var statuses = new List<string?>();
        foreach (var host in new[] { forwardAuth, jellyfin, paired })
        {
            using var repointed = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, Import(host, """ "mode": "open" """));
            statuses.Add(await CodeAsync(repointed));
        }

        // A tab of someone else's could open any name its variable stands for.
        using var claimed = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, Import("alice-home.example.com", """ "mode": "open" """));
        foreach (var form in (string[])["https:/a.example.com/", "https:\\\\a.example.com\\x", "//a.example.com", "HTTPS://user@a.example.com:443",
            "https://me:{komga}@b.example.com/", "https://x.{email}/", "https://bücher.{domain}/"])
        {
            Assert.True(TabUrls.CouldOpen(form, "a.example.com"), form);
        }

        Assert.False(TabUrls.CouldOpen("/a.example.com", "a.example.com"));
        Assert.False(TabUrls.CouldOpen("http://[fd00::10]:8080/?u={username}", "a.example.com"));
        using var variable = await SendAsync(HttpMethod.Post, "/tabs", token,
            $$"""{ "name": "{{Unique("vars")}}", "url": "https://rigging.example.com/?k={komga}", "image": "plugins/images/tabs/x.png" }""");
        using var pairedWider = await SendAsync(HttpMethod.Patch, $"/tabs/{pairedTab}", token, """{ "group": "Guest" }""");
        using var pairedOff = await SendAsync(HttpMethod.Patch, $"/tabs/{pairedTab}", token, """{ "enabled": false }""");
        using var pairedGone = await SendAsync(HttpMethod.Delete, $"/tabs/{pairedTab}", token);
        using var categoryGone = await SendAsync(HttpMethod.Delete, $"/categories/{categoryId}", token);

        Assert.Equal(["auth.high-risk", "auth.high-risk", "auth.high-risk"], statuses);
        Assert.Equal("auth.high-risk", await CodeAsync(claimed));
        Assert.Equal("auth.high-risk", await CodeAsync(variable));
        Assert.Equal("auth.high-risk", await CodeAsync(pairedWider));
        Assert.Equal("auth.high-risk", await CodeAsync(pairedOff));
        Assert.Equal("auth.high-risk", await CodeAsync(pairedGone));
        Assert.Equal("owner.not-yours", await CodeAsync(categoryGone));
        Assert.False(await Factory.QueryAsync(db => db.AuditLog.AnyAsync(a => a.Via == $"api:{id}" && a.Action == ApiTokenTrust.AppliedAction, Cancel)));
    }

    /// <summary>While the docked apps can't be read, any tab may have a pairing an Admin granted.</summary>
    [Fact]
    public async Task A_tokens_change_to_a_tab_that_may_be_docked_needs_approval()
    {
        var (token, _) = await WiringTokenAsync(trusted: true);
        var (app, name, tabId, before) = (Unique("maybe") + ".example.com", Unique("maybe"), 0, (string?)null);
        await Factory.UpdateAsync(async db =>
        {
            var tab = new Tab { Name = name, Url = $"https://{app}/", Type = TabType.Iframe, Owner = ItemOwner.Rigging, Enabled = true, GroupId = GroupLevels.User };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
            tabId = tab.Id;
            before = await db.Settings.Where(s => s.Name == DockApps.Section).Select(s => s.Json).SingleOrDefaultAsync(Cancel);
        });
        await StoreAsync("""{"apps":7}""");
        try
        {
            foreach (var body in new[] { $$"""{ "url": "https://{{app}}/other" }""", """{ "group": "Guest" }""", """{ "enabled": false }""" })
            {
                using var refused = await SendAsync(HttpMethod.Patch, $"/tabs/{tabId}", token, body);
                Assert.Equal((body, "auth.high-risk"), (body, await CodeAsync(refused)));
            }

            using var deleted = await SendAsync(HttpMethod.Delete, $"/tabs/{tabId}", token);
            Assert.Equal("auth.high-risk", await CodeAsync(deleted));
            using var gate = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, Import(Unique("new") + ".example.com", """ "mode": "open" """));
            Assert.Equal("auth.high-risk", await CodeAsync(gate));

            // What a pairing has nothing to do with is its own as before.
            using var renamed = await SendAsync(HttpMethod.Patch, $"/tabs/{tabId}", token, $$"""{ "name": "{{name}}-2" }""");
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);

            // After a repair the same counts for one that has to pair again, and for its app on the gate.
            await Factory.UpdateAsync(async db =>
            {
                db.GatedApps.Add(new GatedApp { Host = app, BackendUrl = "http://192.168.0.28/", TabId = tabId, Owner = ItemOwner.Rigging });
                await db.SaveChangesAsync(Cancel);
            });
            await StoreAsync("""{"apps":{},"pairAgain":{"ID":{"name":"App","gated":true}}}""".Replace("ID", $"{tabId}", StringComparison.Ordinal));
            using var repointed = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, Import(app, """ "mode": "open" """));
            using var widened = await SendAsync(HttpMethod.Patch, $"/tabs/{tabId}", token, """{ "group": "Guest" }""");
            using var gone = await SendAsync(HttpMethod.Delete, $"/tabs/{tabId}", token);
            Assert.Equal(["auth.high-risk", "auth.high-risk", "auth.high-risk"], [await CodeAsync(repointed), await CodeAsync(widened), await CodeAsync(gone)]);
        }
        finally
        {
            await StoreAsync(before);
        }

    }

    private Task StoreAsync(string? json) => Factory.UpdateAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == DockApps.Section).ExecuteDeleteAsync(Cancel);
        if (json is not null)
        {
            db.Settings.Add(new SettingsSection { Name = DockApps.Section, Json = json, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        }
    });

    /// <summary>A tab whose app has to pair again is an Admin's to change, and so is a docked tab's app on the gate.</summary>
    [Theory]
    [InlineData("""{"apps":{},"pairAgain":{"ID":{"name":"App","gated":true}}}""", true, true)]
    [InlineData("""{"apps":{},"pairAgain":{"ID":{"name":"App","gated":true}}}""", true, false)]
    [InlineData("""{"apps":{},"pairAgain":{"ID":{"name":"App","gated":false}}}""", true, true)]
    [InlineData("""{"apps":{},"pairAgain":{"ID":{"name":"App","gated":false}}}""", true, false)]
    [InlineData("""{"apps":{"ID":DOCKED}}""", false, true)]
    [InlineData("""{"apps":{"ID":DOCKED}}""", false, false)]
    [InlineData("""{"apps":5}""", true, true)]
    [InlineData("""{"apps":5}""", true, false)]
    public async Task A_docked_tab_and_its_app_on_the_gate_need_approval(string stored, bool waits, bool tabsOwn)
    {
        var (token, _) = await WiringTokenAsync(trusted: true);
        var unreadable = stored.Contains(":5", StringComparison.Ordinal);
        var (host, tabId, appId, before) = (Unique("again") + ".example.com", 0, 0, (string?)null);
        await Factory.UpdateAsync(async db =>
        {
            var tab = new Tab { Name = Unique("again"), Url = $"https://{host}/", Type = TabType.Iframe, Owner = ItemOwner.Rigging, Enabled = true, GroupId = GroupLevels.User };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
            tabId = tab.Id;
            before = await db.Settings.Where(s => s.Name == DockApps.Section).Select(s => s.Json).SingleOrDefaultAsync(Cancel);
        });
        var docked = JsonSerializer.Serialize(new DockApp { Origin = $"https://{host}" }, JsonSerializerOptions.Web);
        await StoreAsync(stored.Replace("ID", $"{tabId}", StringComparison.Ordinal).Replace("DOCKED", docked, StringComparison.Ordinal));
        try
        {
            foreach (var body in new[] { $$"""{ "url": "https://{{host}}/other" }""", """{ "group": "Guest" }""", """{ "enabled": false }""", """{ "opens": "new-window" }""" })
            {
                using var refused = await SendAsync(HttpMethod.Patch, $"/tabs/{tabId}", token, body);
                Assert.Equal((body, !waits && body.Contains("url", StringComparison.Ordinal) ? "tab.docked" : "auth.high-risk"), (body, await CodeAsync(refused)));
            }

            await Factory.UpdateAsync(async db =>
            {
                // Made for the tab, or added on the Gate page.
                var app = new GatedApp { Host = host, BackendUrl = "http://192.168.0.28/", TabId = tabsOwn ? tabId : null, Owner = ItemOwner.Rigging };
                db.GatedApps.Add(app);
                await db.SaveChangesAsync(Cancel);
                appId = app.Id;
            });
            using var off = await SendAsync(HttpMethod.Patch, $"/gate/apps/{appId}", token, """{ "enabled": false }""");
            using var offByFile = await SendAsync(HttpMethod.Post, "/gate/import?preview=false", token, Import(host, """ "enabled": false """, "http://192.168.0.28/"));
            using var plan = await SendAsync(HttpMethod.Post, "/plans", token, $$"""{ "steps": [ { "op": "gate.app.delete", "id": {{appId}} } ] }""");
            using var gone = await SendAsync(HttpMethod.Delete, $"/gate/apps/{appId}", token);
            using var tabGone = await SendAsync(HttpMethod.Delete, $"/tabs/{tabId}", token);
            if (unreadable)
            {
                // For anybody, until it's repaired.
                Assert.Equal((HttpStatusCode.Conflict, HttpStatusCode.Conflict), (gone.StatusCode, plan.StatusCode));
            }
            else
            {
                Assert.Equal(("auth.high-risk", waits ? "High" : "Normal"),
                    (await CodeAsync(gone), JsonElement.Parse(await plan.Content.ReadAsStringAsync(Cancel)).GetProperty("risk").GetString()));
            }

            // The API has no field for a maintenance page, so that's no way round it.
            foreach (var body in new[] { """{ "maintenance": true }""", """{ "maintenance": { "enabled": true } }""", """{ "maintenanceMessage": "Gone" }""" })
            {
                using var maintenance = await SendAsync(HttpMethod.Patch, $"/gate/apps/{appId}", token, body);
                Assert.False(maintenance.IsSuccessStatusCode, body);
            }

            Assert.Equal(["auth.high-risk", "auth.high-risk", "auth.high-risk"], [await CodeAsync(off), await CodeAsync(offByFile), await CodeAsync(tabGone)]);
            await Factory.UpdateAsync(async db =>
            {
                Assert.True(await db.GatedApps.SingleAsync(a => a.Id == appId, Cancel) is { Enabled: true, Maintenance: false });
                Assert.Equal($"https://{host}/", (await db.Tabs.SingleAsync(t => t.Id == tabId, Cancel)).Url);
            });

            // An ordinary tab's app stays the token's own.
            await StoreAsync(before);
            using var own = await SendAsync(HttpMethod.Delete, $"/gate/apps/{appId}", token);
            Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
        }
        finally
        {
            await StoreAsync(before);
        }
    }

    [Theory]
    [InlineData("/categories", """{ "name": "Media", "image": "plugins/images/tabs/x.png" }""")]
    [InlineData("/gate/import?preview=false", """{ "format": "homeport-gate/1.1", "apps": [{ "host": "late.example.com", "upstream": "http://192.168.0.29" }] }""")]
    public async Task Turning_it_off_stops_a_request_already_in_flight(string path, string body)
    {
        var hook = new BeforeWrite();
        await using var factory = new HomePortFactory { TestServices = services => services.ConfigureDbContext<HomePortDb>(o => o.AddInterceptors(hook)) };
        var owner = await factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var (token, id) = await ServiceTokenAsync(owner, "rigging", factory, AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.GateWrite);
        await factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.TrustedSince, DateTime.UtcNow), Cancel));
        hook.Before = () => factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.TrustedSince, (DateTime?)null), Cancel));
        using var client = factory.AnonymousClient();
        using var request = AdminApiTests.Request(HttpMethod.Post, Base + path, token);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal("auth.high-risk", await CodeAsync(response));
        Assert.False(await factory.QueryAsync(async db => await db.Categories.AnyAsync(c => c.Name == "Media", Cancel) ||
                                                          await db.GatedApps.AnyAsync(a => a.Host == "late.example.com", Cancel)));
    }

    [Fact]
    public async Task The_gate_only_connects_to_loopback_for_an_app_that_allows_it()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new DnsEndPoint("localhost", ((IPEndPoint)listener.LocalEndpoint).Port);

        await Assert.ThrowsAsync<HttpRequestException>(async () => await BackendConnect.ConnectAsync(endpoint, allowLocal: false, Cancel));
        await using var allowed = await BackendConnect.ConnectAsync(endpoint, allowLocal: true, Cancel);
        Assert.True(allowed.CanWrite);
    }

    private sealed class BeforeWrite : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public Func<Task>? Before { get; set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.TransactionStartingEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (eventData.IsolationLevel == System.Data.IsolationLevel.Serializable && Before is { } before)
            {
                Before = null;
                await before();
            }

            return result;
        }
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString();

    private static string Import(string host, string extra, string upstream = "http://192.168.0.30:8096") =>
        $$"""{ "format": "homeport-gate/1.1", "apps": [{ "host": "{{host}}", "upstream": "{{upstream}}", {{extra}} }] }""";

    private string Code() => Totp.Code(Secret, Totp.StepAt(Factory.Services.GetRequiredService<TimeProvider>().GetUtcNow()));

    private string WrongCode()
    {
        var step = Totp.StepAt(Factory.Services.GetRequiredService<TimeProvider>().GetUtcNow());
        var accepted = Enumerable.Range(-3, 7).Select(offset => Totp.Code(Secret, step + offset)).ToHashSet();
        return Enumerable.Range(0, 1_000_000).Select(n => n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).First(c => !accepted.Contains(c));
    }

    private async Task SetTotpAsync(User user)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), Secret, Cancel);
    }

    private async Task<(string Token, int Id)> WiringTokenAsync(bool trusted)
    {
        // As on a real install: apps live under the app domain.
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, Cancel);
            gate.AppDomain = "example.com";
            await settings.SaveAsync(GateSettings.Section, gate, Cancel);
        });
        var owner = await Factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var made = await ServiceTokenAsync(owner, "rigging", AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.GateRead, AgentScopes.GateWrite);
        if (trusted)
        {
            await TrustAsync(made.Id);
        }

        return made;
    }

    private async Task TrustAsync(int id)
    {
        var owner = await Factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.User!).SingleAsync(Cancel));
        await SetTotpAsync(owner);
        Assert.Null(await SetAsync(owner, id, true, Code()));
    }

    private async Task<string?> SetAsync(User admin, int id, bool on, string? code)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, "trust-" + admin.Id));
        return (await ApiTokenTrust.SetAsync(call, id, on, code, Cancel))?.Code;
    }

    private Task<DateTime?> SinceAsync(int id) =>
        Factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.TrustedSince).SingleAsync(Cancel));

    private async Task<(string Token, int Id)> ServiceTokenAsync(User owner, string owns, params string[] scopes) =>
        await ServiceTokenAsync(owner, owns, Factory, scopes);

    private static async Task<(string Token, int Id)> ServiceTokenAsync(User owner, string owns, HomePortFactory factory, params string[] scopes)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var call = Confirmed.Page(scope.ServiceProvider, owner);
        var (created, error) = await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest(null, ApiTokensAdmin.ServiceDefaultDays, scopes)
        {
            Kind = ApiToken.KindService,
            AgentName = "Rigging on nas",
            OwnerScope = owns,
        }, Cancel);
        Assert.Null(error);
        return (created!.Token, created.Id);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, string? body = null)
    {
        using var client = Factory.AnonymousClient();
        using var request = AdminApiTests.Request(method, Base + path, token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, Cancel);
    }
}
