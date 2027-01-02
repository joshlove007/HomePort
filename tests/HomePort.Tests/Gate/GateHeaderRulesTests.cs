using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>An app's header rules: what they do to real requests, what they may never touch, and where secret values live.</summary>
public sealed class GateHeaderRulesTests(GateEdgeFixture fixture) : IClassFixture<GateEdgeFixture>
{
    private const GateHeaderDirection ToApp = GateHeaderDirection.Request;
    private const GateHeaderDirection ToBrowser = GateHeaderDirection.Response;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Theory]
    [InlineData("Remote-User")]
    [InlineData("remote-anything")]
    [InlineData("X-Remote-User")]
    [InlineData("X-HomePort-Bar")]
    [InlineData("X-Auth-Request-User")]
    [InlineData("X-WebAuth-User")]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Forwarded-Prefix")]
    [InlineData("x-forwarded-user")]
    [InlineData("Forwarded")]
    [InlineData("X-Real-IP")]
    [InlineData("X-Original-URL")]
    [InlineData("X-Rewrite-URL")]
    [InlineData("x-envoy-original-path")]
    [InlineData("X-Replaced-Path")]
    [InlineData("X-Request-URI")]
    [InlineData("Host")]
    [InlineData("Cookie")]
    [InlineData("set-cookie")]
    [InlineData("Clear-Site-Data")]
    [InlineData("Content-Security-Policy")]
    [InlineData("Content-Security-Policy-Report-Only")]
    [InlineData("X-Frame-Options")]
    [InlineData("Connection")]
    [InlineData("Transfer-Encoding")]
    [InlineData("Upgrade")]
    [InlineData("TE")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Content-Length")]
    [InlineData("Content-Encoding")]
    [InlineData("Cache-Control")]
    [InlineData("CDN-Cache-Control")]
    [InlineData("Vary")]
    [InlineData("ETag")]
    [InlineData("If-None-Match")]
    [InlineData("Sec-Fetch-Site")]
    [InlineData("Sec-WebSocket-Protocol")]
    [InlineData("Access-Control-Allow-Origin")]
    [InlineData("Dock-Request")]
    [InlineData("X-Accel-Redirect")]
    [InlineData("X_Api_Key")]
    [InlineData("")]
    [InlineData("X Api")]
    [InlineData("X-Api:")]
    [InlineData("X-Api\r\nRemote-User")]
    [InlineData("X-Äpi")]
    public void Names_that_sign_in_framing_caching_or_the_connection_depend_on_are_refused(string name)
    {
        var rule = new GateHeaderRule { Direction = ToApp, Name = name, Value = "x" };

        Assert.NotNull(GateHeaderRules.Refusal(name));
        Assert.NotNull(GateHeaderRules.Parse([rule], [], moved: false).Error);
        // A row that got into the database some other way is left out when the gate loads it.
        Assert.Empty(GateHeaderRules.Compile([rule], null));
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("X-Api-Key")]
    [InlineData("Strict-Transport-Security")]
    [InlineData("Referrer-Policy")]
    [InlineData("Server")]
    [InlineData("X-Powered-By")]
    [InlineData("Accept-Language")]
    [InlineData("X-Script-Name")]
    [InlineData("X-HTTP-Method-Override")]
    [InlineData("X-Envoy-Upstream-Service-Time")]
    public void Ordinary_names_are_allowed(string name) => Assert.Null(GateHeaderRules.Refusal(name));

    [Theory]
    [InlineData("a\r\nRemote-User: admin")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("a\tb")]
    [InlineData("café")]
    [InlineData("{client}")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(SecretStore.Masked)]
    public void Values_that_could_break_out_or_mean_nothing_are_refused(string value) =>
        Assert.NotNull(GateHeaderRules.Parse([new() { Name = "X-Test", Value = value }], [], moved: false).Error);

    [Fact]
    public void Json_in_a_value_is_not_a_placeholder() =>
        Assert.Null(GateHeaderRules.Parse([new() { Direction = ToBrowser, Name = "NEL", Value = """{"report_to":"x","max_age":0}""" }], [], moved: false).Error);

    [Fact]
    public void A_stored_secret_is_kept_only_for_its_own_header_at_its_own_address()
    {
        List<GateHeaderRule> stored = [new() { Name = "X-Api-Key", Secret = true, SecretKey = "k1" }];
        GateHeaderRule Kept(string name) => new() { Name = name, Secret = true, Value = SecretStore.Masked };

        Assert.Equal("k1", Assert.Single(GateHeaderRules.Parse([Kept("x-api-key")], stored, moved: false).Rules).SecretKey);
        Assert.Null(Assert.Single(GateHeaderRules.Parse([Kept("X-Other")], stored, moved: false).Rules).SecretKey);
        Assert.Contains("again", GateHeaderRules.Parse([Kept("X-Api-Key")], stored, moved: true).Error, StringComparison.Ordinal);
        Assert.Null(GateHeaderRules.Parse([new() { Name = "X-Api-Key", Secret = true, Value = "" }], stored, moved: true).Error);
        // Never turned into a visible value, sent to the browser, or ambiguous.
        Assert.NotNull(GateHeaderRules.Parse([new() { Name = "X-Api-Key", Value = SecretStore.Masked }], stored, moved: false).Error);
        Assert.NotNull(GateHeaderRules.Parse([new() { Direction = ToBrowser, Name = "X-Api-Key", Secret = true, Value = "v" }], stored, moved: false).Error);
        Assert.NotNull(GateHeaderRules.Parse([Kept("X-Api-Key"), Kept("X-Api-Key")], stored, moved: false).Error);
        // A key that comes in from outside is never used.
        Assert.Null(Assert.Single(GateHeaderRules.Parse([new() { Name = "X-Mine", Secret = true, SecretKey = "k1" }], stored, moved: false).Rules).SecretKey);
    }

    [Theory]
    [InlineData("http://192.168.0.2:80/", false, "http://192.168.0.2/other", false, false)]
    [InlineData("http://192.168.0.2/", false, "http://192.168.0.3/", false, true)]
    [InlineData("http://192.168.0.2/", false, "http://192.168.0.2:81/", false, true)]
    [InlineData("https://192.168.0.2/", false, "http://192.168.0.2:443/", false, true)]
    [InlineData("https://192.168.0.2/", false, "https://192.168.0.2/", true, true)]
    [InlineData("https://192.168.0.2/", true, "https://192.168.0.2/", false, false)]
    public void A_new_address_or_a_weaker_certificate_check_counts_as_moved(string before, bool anyBefore, string after, bool anyAfter, bool moved) =>
        Assert.Equal(moved, GateHeaderRules.Moved(before, anyBefore, after, anyAfter));

    [Fact]
    public async Task Request_rules_run_in_order_after_the_gates_own_and_fill_in_placeholders()
    {
        var host = await AddAppAsync(
            Rule(ToApp, GateHeaderAction.Set, "X-Client", "{client-ip} {scheme}://{host}"),
            Rule(ToApp, GateHeaderAction.Set, "X-Order", "one"),
            Rule(ToApp, GateHeaderAction.Add, "X-Order", "two"),
            Rule(ToApp, GateHeaderAction.Remove, "X-Gone"),
            Rule(ToApp, GateHeaderAction.Set, "Authorization", "Basic abc"));

        using var response = await SendAsync(host, "/", ("X-Client", "spoofed"), ("X-Order", "zero"), ("X-Gone", "here"), ("Authorization", "Bearer browser"));
        var echo = await EchoAsync(response);

        Assert.Equal($"203.0.113.9 https://{host}", Header(echo, "x-client"));
        Assert.Equal("one,two", Header(echo, "x-order")?.Replace(" ", "", StringComparison.Ordinal));
        Assert.Null(Header(echo, "x-gone"));
        Assert.Equal("Basic abc", Header(echo, "authorization"));
        Assert.Equal("203.0.113.9", Header(echo, "x-real-ip"));
    }

    [Fact]
    public async Task Response_rules_change_the_apps_answer_and_hsts_only_goes_out_over_https()
    {
        var host = await AddAppAsync(
            Rule(ToBrowser, GateHeaderAction.Remove, "X-Powered-By"),
            Rule(ToBrowser, GateHeaderAction.Set, "Server", "web"),
            Rule(ToBrowser, GateHeaderAction.Add, "X-Many", "b"),
            Rule(ToBrowser, GateHeaderAction.Set, "Strict-Transport-Security", "max-age=86400"));
        const string Path = "/?h=X-Powered-By:Thing&h=X-Many:a";

        using var secure = await SendAsync(host, Path);
        using var plain = await SendAsync(host, Path, ("X-Forwarded-Proto", "http"));

        Assert.False(secure.Headers.Contains("X-Powered-By"));
        Assert.Equal(["web"], secure.Headers.GetValues("Server"));
        Assert.Equal(["a", "b"], secure.Headers.GetValues("X-Many"));
        Assert.Equal(["max-age=86400"], secure.Headers.GetValues("Strict-Transport-Security"));
        Assert.False(plain.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task A_bad_row_in_the_database_never_touches_sign_in_headers()
    {
        var host = await AddAppAsync(
            Rule(ToApp, GateHeaderAction.Set, "Remote-User", "admin"),
            Rule(ToApp, GateHeaderAction.Set, "Cookie", "a=b"),
            Rule(ToApp, GateHeaderAction.Set, "X-Fine", "bad\r\nRemote-User: admin"),
            Rule(ToApp, GateHeaderAction.Set, "X-Empty"),
            Rule(ToBrowser, GateHeaderAction.Set, "Referrer-Policy", "bad\r\nX-Other: 1"),
            Rule(ToBrowser, GateHeaderAction.Set, "Set-Cookie", "homeport_session=x"),
            Rule(ToBrowser, GateHeaderAction.Set, "Cache-Control", "public"),
            Rule(ToApp, GateHeaderAction.Set, "X-Kept", "yes"));

        using var response = await SendAsync(host, "/no-store", ("X-Fine", "browser"), ("X-Empty", "browser"));
        var echo = await EchoAsync(response);

        Assert.Equal("yes", Header(echo, "x-kept"));
        Assert.Null(Header(echo, "remote-user"));
        Assert.Null(Header(echo, "cookie"));
        Assert.Null(Header(echo, "x-fine"));
        Assert.Null(Header(echo, "x-empty"));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task A_secret_typed_in_the_editor_reaches_the_app_and_nothing_else()
    {
        var secret = "s3cret-" + Guid.NewGuid().ToString("N");
        var host = await AddAppAsync();
        var form = await FormAsync(host);
        form.HeaderRules = [new() { Name = "X-Api-Key", Secret = true, Value = secret }];

        Assert.Null(await SaveAsync(form));

        var app = await AppAsync(host);
        var rule = Assert.Single(app.HeaderRules);
        Assert.Null(rule.Value);
        var stored = await SecretAsync(rule.SecretKey!);
        Assert.NotNull(stored);
        Assert.DoesNotContain(secret, stored.ProtectedValue, StringComparison.Ordinal);
        Assert.Equal(SecretStore.Masked, Assert.Single((await FormAsync(host)).HeaderRules).Value);
        Assert.Null(Assert.Single((await FormAsync(host)).HeaderRules).SecretKey);
        using (var response = await SendAsync(host, "/"))
        {
            Assert.Equal(secret, Header(await EchoAsync(response), "x-api-key"));
        }

        var trial = GateSimulator.Try(Factory.Services.GetRequiredService<GateConfig>(), Factory.Services.GetRequiredService<UnknownHosts>(), [],
            new Uri($"https://{host}/"), null, IPAddress.Parse("203.0.113.9"));
        Assert.Equal(["To the app: sets X-Api-Key: (secret)"], trial!.Headers);
        var log = await Factory.QueryAsync(db => db.AuditLog.Select(a => a.Detail).ToListAsync(Cancel));
        Assert.DoesNotContain(log, detail => detail?.Contains(secret, StringComparison.Ordinal) == true);
        Assert.Contains(log, detail => detail?.Contains(host, StringComparison.Ordinal) == true && detail.Contains(nameof(GatedApp.HeaderRules), StringComparison.Ordinal));

        // Saved again as shown, it stays; replaced, the old one goes.
        Assert.Null(await SaveAsync(await FormAsync(host)));
        Assert.Equal(rule.SecretKey, Assert.Single((await AppAsync(host)).HeaderRules).SecretKey);
        var replacing = await FormAsync(host);
        replacing.HeaderRules[0].Value = "second";
        Assert.Null(await SaveAsync(replacing));
        Assert.Null(await SecretAsync(rule.SecretKey!));
        using (var response = await SendAsync(host, "/"))
        {
            Assert.Equal("second", Header(await EchoAsync(response), "x-api-key"));
        }

        // Another address needs it typed again; a deleted app takes it along.
        var moving = await FormAsync(host);
        moving.BackendUrl = "http://192.168.0.77/";
        Assert.Contains("again", (await SaveAsync(moving))!.Message, StringComparison.Ordinal);
        var saved = await AppAsync(host);
        var key = Assert.Single(saved.HeaderRules).SecretKey!;
        Assert.NotNull(await SecretAsync(key));
        Assert.Null(await RunAsync((services, caller) => GateAdmin.DeleteAppAsync(services.GetRequiredService<HomePortDb>(), caller, TimeProvider.System, saved.Id)));
        Assert.Null(await SecretAsync(key));
    }

    [Theory]
    [InlineData(GateHeaderAction.Set, false)]
    [InlineData(GateHeaderAction.Add, false)]
    [InlineData(GateHeaderAction.Set, true)]
    [InlineData(GateHeaderAction.Add, true)]
    public async Task A_secrets_header_only_ever_comes_from_its_rule(GateHeaderAction action, bool lostKeys)
    {
        var host = await AddAppAsync();
        var form = await FormAsync(host);
        form.HeaderRules = [new() { Action = action, Name = "X-Api-Key", Secret = true, Value = lostKeys ? "typed" : null }];
        Assert.Null(await SaveAsync(form));
        if (lostKeys)
        {
            using (var before = await SendAsync(host, "/", ("x-api-key", "browser")))
            {
                Assert.Equal("typed", Header(await EchoAsync(before), "x-api-key"));
            }

            // As after a restore without the key ring: the row is there, but can't be decrypted.
            var name = "gate.header." + Assert.Single((await AppAsync(host)).HeaderRules).SecretKey;
            await Factory.UpdateAsync(db => db.Secrets.Where(s => s.Name == name).ExecuteUpdateAsync(s => s.SetProperty(x => x.ProtectedValue, "unreadable"), Cancel));
            await ReloadAsync();
        }

        using var response = await SendAsync(host, "/", ("x-api-key", "browser"));

        Assert.Null(Header(await EchoAsync(response), "x-api-key"));
        var app = await AppAsync(host);
        var shown = await FormAsync(host);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var readable = await GateHeaderRules.ReadSecretsAsync(scope.ServiceProvider.GetRequiredService<SecretStore>(), [app], Cancel);
            GateHeaderRules.ShowUnreadable(shown.HeaderRules, app.HeaderRules, readable.Keys.ToHashSet());
        }

        Assert.True(GateHeaderRulesEditor.NeedsValue(Assert.Single(shown.HeaderRules)));
        // Saved without typing it again, the stored one stays, in case the key ring comes back.
        Assert.Null(await SaveAsync(shown));
        Assert.Equal(app.HeaderRules[0].SecretKey, Assert.Single((await AppAsync(host)).HeaderRules).SecretKey);
    }

    [Fact]
    public async Task An_import_never_takes_a_secrets_text_but_keeps_the_stored_one()
    {
        var host = await AddAppAsync();
        var form = await FormAsync(host);
        form.HeaderRules = [new() { Name = "X-Api-Key", Secret = true, Value = "stored" }];
        Assert.Null(await SaveAsync(form));
        string File(string app, string value) => $$"""
            { "format": "homeport-gate/1.1", "apps": [ { "host": "{{app}}", "upstream": "{{fixture.Backend.Url}}", "allowLocalBackend": true, "mode": "open", "headerRules": [
              { "on": "request", "action": "set", "name": "X-Api-Key", "value": "{{value}}", "secret": true },
              { "on": "response", "action": "remove", "name": "Server" } ] } ] }
            """;

        var plain = await ImportAsync(File(host, "typed-in-a-file"));
        var kept = await ImportAsync(File(host, SecretStore.Masked));
        var other = "new-" + host;
        var elsewhere = await ImportAsync(File(other, SecretStore.Masked));

        Assert.Contains("secret", Assert.Single(plain.Errors), StringComparison.Ordinal);
        Assert.DoesNotContain("typed-in-a-file", plain.Errors[0], StringComparison.Ordinal);
        Assert.Empty(kept.Errors);
        Assert.True(Assert.Single(kept.Changes).ChangesAccess);
        using (var response = await SendAsync(host, "/"))
        {
            Assert.Equal("stored", Header(await EchoAsync(response), "x-api-key"));
        }

        // Imported somewhere without that secret, the rule waits for it.
        Assert.Empty(elsewhere.Errors);
        Assert.Null((await AppAsync(other)).HeaderRules[0].SecretKey);
        using (var response = await SendAsync(other, "/"))
        {
            Assert.Null(Header(await EchoAsync(response), "x-api-key"));
        }
    }

    private static GateHeaderRule Rule(GateHeaderDirection direction, GateHeaderAction action, string name, string? value = null) =>
        new() { Direction = direction, Action = action, Name = name, Value = value };

    private async Task<string> AddAppAsync(params GateHeaderRule[] rules)
    {
        var host = "hdr-" + Guid.NewGuid().ToString("N")[..10] + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = host, BackendUrl = fixture.Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, HeaderRules = [.. rules] });
            await db.SaveChangesAsync();
        });
        await ReloadAsync();
        return host;
    }

    private Task ReloadAsync() => Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);

    private Task<GatedApp> AppAsync(string host) => Factory.QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == host, Cancel));

    private Task<Secret?> SecretAsync(string key) => Factory.QueryAsync(db => db.Secrets.AsNoTracking().SingleOrDefaultAsync(s => s.Name == "gate.header." + key, Cancel));

    private async Task<GateAppForm> FormAsync(string host) => GateAdmin.ToForm(await AppAsync(host), new HashSet<int>(), new HashSet<int>());

    private Task<AdminError?> SaveAsync(GateAppForm form) => RunAsync((services, caller) => GateAdmin.SaveAppAsync(services.GetRequiredService<HomePortDb>(), caller,
        TimeProvider.System, services.GetRequiredService<HomePortOptions>(), form, Confirmed.Done, services.GetRequiredService<SecretStore>()));

    private async Task<GateImportPlan> ImportAsync(string file)
    {
        GateImportPlan? plan = null;
        await RunAsync(async (services, caller) =>
        {
            (plan, var error) = await GateImport.ImportAsync(services.GetRequiredService<HomePortDb>(), caller, TimeProvider.System, services.GetRequiredService<HomePortOptions>(), file, Confirmed.Done);
            return error;
        });
        return plan!;
    }

    private async Task<AdminError?> RunAsync(Func<IServiceProvider, CurrentUser, Task<AdminError?>> change)
    {
        var admin = await Factory.AddUserAsync("hdr-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        await using var scope = Factory.Services.CreateAsyncScope();
        var error = await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => change(scope.ServiceProvider, caller), Cancel);
        await ReloadAsync();
        return error;
    }

    private async Task<HttpResponseMessage> SendAsync(string host, string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        request.Headers.Add("X-Forwarded-For", "203.0.113.9");
        if (!headers.Any(header => header.Name == "X-Forwarded-Proto"))
        {
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> EchoAsync(HttpResponseMessage response) => JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

    private static string? Header(JsonElement echo, string name) => echo.GetProperty("headers").TryGetProperty(name, out var value) ? value.GetString() : null;
}
