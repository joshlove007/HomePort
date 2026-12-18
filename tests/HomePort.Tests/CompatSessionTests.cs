using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class CompatSessionTests : IClassFixture<SigninFixture>
{
    private readonly SigninFixture _fixture;

    public CompatSessionTests(SigninFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_compat_cookie_has_the_organizr_claims_and_a_valid_signature()
    {
        var user = await _fixture.AddUserAsync("claims-user", "Correct-horse-1", email: "claims@example.test");

        var (name, token) = await LoginAsync("claims-user");

        var uuid = await _fixture.WithScopeAsync(async s => (await s.GetRequiredService<SettingsStore>().GetAsync<CompatSettings>(CompatSettings.Section)).Uuid);
        var key = await _fixture.WithScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(CompatKeys.HashSecret));
        Assert.Equal(CompatKeys.CookiePrefix + uuid, name);
        var parts = token.Split('.');
        Assert.Equal("""{"typ":"JWT","alg":"HS256"}""", Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[0])));
        Assert.Equal(parts[2], Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key!), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]))));

        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        var claims = payload.RootElement;
        Assert.Equal("Organizr", claims.GetProperty("iss").GetString());
        Assert.Equal("Organizr", claims.GetProperty("aud").GetString());
        Assert.Equal(user.Id, claims.GetProperty("userID").GetInt32());
        Assert.Equal("claims-user", claims.GetProperty("name").GetString());
        Assert.Equal("claims@example.test", claims.GetProperty("email").GetString());
        Assert.Equal("User", claims.GetProperty("group").GetString());
        Assert.Equal(GroupLevels.User, claims.GetProperty("groupID").GetInt32());
        // exp is the session's expiry, set a moment before the token was issued, so whole seconds can round down by one.
        Assert.InRange(claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64(), 86398, 86400);
        var sessionId = claims.GetProperty("sid").GetString();
        Assert.True(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.AnyAsync(x => x.Id == sessionId && x.UserId == user.Id, Cancel)));
    }

    [Fact]
    public async Task The_compat_cookie_alone_signs_requests_in_until_its_session_is_revoked()
    {
        var user = await _fixture.AddUserAsync("gate-user", "Correct-horse-1");
        var (name, token) = await LoginAsync("gate-user");

        var before = await TokenMeAsync(name, token);
        await _fixture.Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        using var afterResponse = await SendWithCookieAsync(HttpMethod.Get, "/api/v2/token/me", name, token);
        using var after = JsonDocument.Parse(await afterResponse.Content.ReadAsStringAsync(Cancel));

        Assert.True(before.GetProperty("loggedin").GetBoolean());
        Assert.Equal("gate-user", before.GetProperty("username").GetString());
        Assert.Equal(token, before.GetProperty("token").GetString());
        Assert.Equal("Guest", after.RootElement.GetProperty("response").GetProperty("data").GetProperty("username").GetString());
        Assert.Contains(SigninFixture.SetCookies(afterResponse), c => c.StartsWith(name + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_signed_with_another_key_is_rejected()
    {
        var user = await _fixture.AddUserAsync("forge-target", "Correct-horse-1", groupId: GroupLevels.Admin);
        var (name, real) = await LoginAsync("forge-target");
        var sessionId = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.Where(x => x.UserId == user.Id).Select(x => x.Id).FirstAsync(Cancel));
        var forged = CompatToken.Create(new CompatTokenClaims(user.Id, user.Username, null, null, "Admin", 0, sessionId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)), "not-the-key");

        var me = await TokenMeAsync(name, forged);
        using var validate = await ValidateAsync(forged);

        Assert.False(me.GetProperty("loggedin").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, validate.StatusCode);
        Assert.Equal("""{"response":{"result":"error","message":"Token was invalid","data":false}}""", await validate.Content.ReadAsStringAsync(Cancel));
        Assert.NotEqual(real, forged);
    }

    [Fact]
    public async Task Validate_accepts_a_live_token_and_logout_ends_it()
    {
        await _fixture.AddUserAsync("validated", "Correct-horse-1");
        var (name, token) = await LoginAsync("validated");

        using var valid = await ValidateAsync(token);
        using var validBody = JsonDocument.Parse(await valid.Content.ReadAsStringAsync(Cancel));
        using var logout = await SendWithCookieAsync(HttpMethod.Get, "/api/v2/logout", name, token);
        using var afterLogout = await ValidateAsync(token);

        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.Equal("Token is valid", validBody.RootElement.GetProperty("response").GetProperty("message").GetString());
        Assert.Equal("validated", validBody.RootElement.GetProperty("response").GetProperty("data").GetProperty("username").GetString());
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        var cleared = SigninFixture.SetCookies(logout).ToList();
        Assert.Contains(cleared, c => c.StartsWith(name + "=;", StringComparison.Ordinal));
        Assert.Contains(cleared, c => c.StartsWith("jellyfin_credentials=;", StringComparison.Ordinal));
        // komga_token only goes when the browser has one, as in Organizr.
        Assert.DoesNotContain(cleared, c => c.StartsWith("komga_token=", StringComparison.Ordinal));
        using var withKomga = await SendWithCookieAsync(HttpMethod.Get, "/api/v2/logout", "komga_token", "abc");
        Assert.Contains(SigninFixture.SetCookies(withKomga), c => c.StartsWith("komga_token=;", StringComparison.Ordinal));
        Assert.Contains(cleared, c => c.StartsWith("organizr_user_uuid=", StringComparison.Ordinal) && !c.StartsWith("organizr_user_uuid=;", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Forbidden, afterLogout.StatusCode);
        Assert.Contains("Token was not in approved list", await afterLogout.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Callers_can_list_and_revoke_their_own_sessions()
    {
        var user = await _fixture.AddUserAsync("two-browsers", "Correct-horse-1");
        var (name, first) = await LoginAsync("two-browsers");
        var (_, second) = await LoginAsync("two-browsers");

        var me = await TokenMeAsync(name, first);
        var sessions = me.GetProperty("tokenList").EnumerateArray().ToList();
        var otherId = sessions.Single(s => s.GetProperty("token").ValueKind == JsonValueKind.Null).GetProperty("id").GetInt64();
        using var revoke = await SendWithCookieAsync(HttpMethod.Delete, "/api/v2/token/" + otherId.ToString(System.Globalization.CultureInfo.InvariantCulture), name, first);

        Assert.Equal(2, sessions.Count);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.False((await TokenMeAsync(name, second)).GetProperty("loggedin").GetBoolean());
        Assert.True((await TokenMeAsync(name, first)).GetProperty("loggedin").GetBoolean());
        Assert.Equal(1, await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.CountAsync(x => x.UserId == user.Id && x.Revoked, Cancel)));
    }

    [Fact]
    public async Task The_api_key_acts_as_admin_on_compat_routes()
    {
        // test/ldap answers 422 only while no directory is configured; don't depend on what other tests saved.
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings());
        using var client = _fixture.Factory.AnonymousClient();
        using var before = await client.PostAsync(new Uri("/api/v2/test/ldap", UriKind.Relative), null, Cancel);
        var key = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));

        using var header = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/test/ldap", UriKind.Relative));
        header.Headers.Add("token", key);
        using var withHeader = await client.SendAsync(header, Cancel);
        using var withQuery = await client.PostAsync(new Uri("/api/v2/test/ldap?apikey=" + key, UriKind.Relative), null, Cancel);
        using var wrong = await client.PostAsync(new Uri("/api/v2/test/ldap?apikey=" + new string('x', 20), UriKind.Relative), null, Cancel);
        using var meRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/token/me", UriKind.Relative));
        meRequest.Headers.Add("Token", key);
        using var meResponse = await client.SendAsync(meRequest, Cancel);
        using var me = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.Unauthorized, before.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, withHeader.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, withQuery.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var data = me.RootElement.GetProperty("response").GetProperty("data");
        Assert.Equal("Organizr API", data.GetProperty("username").GetString());
        Assert.Equal(0, data.GetProperty("groupID").GetInt32());
        Assert.False(data.GetProperty("loggedin").GetBoolean());
    }

    [Fact]
    public async Task The_ldap_test_routes_follow_the_organizr_contract()
    {
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings { Hosts = ["ldap://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserPrefix = "CORP\\", BindUsername = "svc-homeport@corp.test" });
        await _fixture.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "Bind-pass-1");
            return true;
        });
        _fixture.Ldap.Accounts["svc-homeport@corp.test"] = "Bind-pass-1";
        _fixture.Ldap.Accounts["CORP\\tester"] = "Tester-pass-1";
        using var admin = await _fixture.Factory.SignedInClientAsync(await _fixture.AddUserAsync("ldap-admin", null, GroupLevels.CoAdmin));

        using var connection = await admin.PostAsync(new Uri("/api/v2/test/ldap", UriKind.Relative), null, Cancel);
        using var good = await admin.PostAsync(new Uri("/api/v2/test/ldap/login", UriKind.Relative), Form(("username", "tester"), ("password", "Tester-pass-1")), Cancel);
        using var bad = await admin.PostAsync(new Uri("/api/v2/test/ldap/login", UriKind.Relative), Form(("username", "tester"), ("password", "nope")), Cancel);
        using var missing = await admin.PostAsync(new Uri("/api/v2/test/ldap/login", UriKind.Relative), Form(("username", "tester")), Cancel);

        Assert.Equal(HttpStatusCode.OK, connection.StatusCode);
        Assert.Contains("LDAP connection successful", await connection.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Contains("Username/Password Failed to authenticate", await bad.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
    }

    [Fact]
    public async Task Imported_organizr_sessions_work_until_the_users_group_changes()
    {
        var user = await _fixture.AddUserAsync("imported-session", null);
        var name = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));
        var key = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetSigningKeyAsync(Cancel));
        var now = DateTimeOffset.UtcNow;
        var token = CompatToken.Create(new CompatTokenClaims(user.Id, user.Username, null, null, "User", GroupLevels.User, null, now, now.AddDays(3)), key);
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = OrganizrImport.ImportedSessionId(token), UserId = user.Id, Created = now.UtcDateTime, Expires = now.AddDays(3).UtcDateTime, LastSeen = now.UtcDateTime });
            await db.SaveChangesAsync(Cancel);
        });

        var before = await TokenMeAsync(name, token);
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.PowerUser), Cancel));
        var after = await TokenMeAsync(name, token);

        Assert.True(before.GetProperty("loggedin").GetBoolean());
        Assert.Equal("imported-session", before.GetProperty("username").GetString());
        Assert.False(after.GetProperty("loggedin").GetBoolean());
        Assert.True(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.Where(x => x.Id == OrganizrImport.ImportedSessionId(token)).Select(x => x.Revoked).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task The_api_key_works_inside_compat_handlers_too()
    {
        var key = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));
        var target = await _fixture.AddUserAsync("api-edited", "Correct-horse-1");
        var tabId = 0;
        await _fixture.Factory.UpdateAsync(async db =>
        {
            var tab = new Tab { Name = "Admins only " + Guid.NewGuid().ToString("N")[..6], Url = "https://x.test", GroupId = GroupLevels.CoAdmin, Enabled = true };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
            tabId = tab.Id;
        });
        using var client = _fixture.Factory.AnonymousClient();

        using var put = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v2/users/{target.Id}", UriKind.Relative))
        {
            Content = new StringContent("""{"email":"api-edited@example.test"}""", Encoding.UTF8, "application/json"),
        };
        put.Headers.Add("Token", key);
        using var updated = await client.SendAsync(put, Cancel);
        using var getTab = new HttpRequestMessage(HttpMethod.Get, new Uri($"/api/v2/tabs/{tabId}", UriKind.Relative));
        getTab.Headers.Add("Token", key);
        using var tabResponse = await client.SendAsync(getTab, Cancel);
        using var withoutKey = await client.GetAsync(new Uri($"/api/v2/tabs/{tabId}", UriKind.Relative), Cancel);
        // The key is for the compat API only, not HomePort's own pages.
        using var adminPage = await client.GetAsync(new Uri("/admin?apikey=" + key, UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("api-edited@example.test", (await _fixture.ReloadAsync(target.Id)).Email);
        Assert.True(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.Action == "user.update" && a.Username == "Organizr API" && a.UserId == null, Cancel)));
        Assert.Equal(HttpStatusCode.OK, tabResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, adminPage.StatusCode);
    }

    [Fact]
    public async Task Cross_site_browsers_cannot_run_the_ldap_tests()
    {
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings());
        using var admin = await _fixture.Factory.SignedInClientAsync(await _fixture.AddUserAsync("ldap-csrf-admin", null, GroupLevels.Admin));

        foreach (var path in new[] { "/api/v2/test/ldap", "/api/v2/test/ldap/login" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = Form(("username", "x"), ("password", "y")) };
            request.Headers.Add("Origin", "https://evil.example");
            using var crossSite = await admin.SendAsync(request, Cancel);
            using var sameSite = await admin.PostAsync(new Uri(path, UriKind.Relative), Form(("username", "x"), ("password", "y")), Cancel);

            Assert.Equal(HttpStatusCode.Unauthorized, crossSite.StatusCode);
            Assert.Contains("Not authorized for current Route: " + path, await crossSite.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
            Assert.DoesNotContain("Not authorized for current Route", await sameSite.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Settings_page_actions_use_the_callers_current_session_and_group()
    {
        var admin = await _fixture.AddUserAsync("access-admin", null, GroupLevels.Admin);
        var coAdmin = await _fixture.AddUserAsync("access-coadmin", null, GroupLevels.CoAdmin);
        using var adminClient = await _fixture.Factory.SignedInClientAsync(admin);
        using var coAdminClient = await _fixture.Factory.SignedInClientAsync(coAdmin);
        var adminCaller = await CallerAsync(admin);
        var coAdminCaller = await CallerAsync(coAdmin);

        var asAdmin = await AccessAsync(adminCaller);
        var asCoAdmin = await AccessAsync(coAdminCaller);
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Cancel));
        var demotedToCoAdmin = await AccessAsync(adminCaller);
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Cancel));
        var demotedToUser = await AccessAsync(adminCaller);
        await _fixture.Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == coAdmin.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        var revoked = await AccessAsync(coAdminCaller);

        Assert.Equal(SigninSettingsPage.SettingsAccess.Admin, asAdmin);
        Assert.Equal(SigninSettingsPage.SettingsAccess.CoAdmin, asCoAdmin);
        Assert.Equal(SigninSettingsPage.SettingsAccess.CoAdmin, demotedToCoAdmin);
        Assert.Equal(SigninSettingsPage.SettingsAccess.None, demotedToUser);
        Assert.Equal(SigninSettingsPage.SettingsAccess.None, revoked);
    }

    private async Task<CurrentUser> CallerAsync(User user)
    {
        var sessionId = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.Where(x => x.UserId == user.Id).Select(x => x.Id).FirstAsync(Cancel));
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    private Task<SigninSettingsPage.SettingsAccess> AccessAsync(CurrentUser caller) =>
        _fixture.WithScopeAsync(s => SigninSettingsPage.AccessAsync(s.GetRequiredService<HomePortDb>(), caller, DateTime.UtcNow, Cancel));

    [Fact]
    public async Task An_organizr_session_carried_over_by_the_importer_keeps_working_with_its_original_cookie()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        // A real Organizr token for the fixture's admin (user 1, group 0), signed with the install's organizrHash.
        var now = DateTimeOffset.UtcNow;
        var token = CompatToken.Create(new CompatTokenClaims(1, "admin", "admin@example.test", null, "Admin", GroupLevels.Admin, null, now.AddDays(-1), now.AddDays(30)), OrganizrFixture.OrganizrHash);
        organizr.Execute($"INSERT INTO tokens VALUES (4, '{token}', 1, 'Real Browser', '192.0.2.20', '2026-01-01 00:00:00', '2999-01-01 00:00:00')");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider);
            await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, new ImportOptions { IncludeSessions = true }, Cancel);
        }

        const string cookie = "organizr_token_11111111-2222-3333-4444-555555555555";
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        async Task<HttpResponseMessage> SendAsync(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
            request.Headers.Add("Cookie", $"{cookie}={token}");
            return await client.SendAsync(request, Cancel);
        }

        using var me = await SendAsync("/api/v2/token/me");
        using var meJson = JsonDocument.Parse(await me.Content.ReadAsStringAsync(Cancel));
        using var adminPage = await SendAsync("/admin");
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Cancel));
        using var afterGroupChange = await SendAsync("/api/v2/token/me");
        using var afterJson = JsonDocument.Parse(await afterGroupChange.Content.ReadAsStringAsync(Cancel));

        var data = meJson.RootElement.GetProperty("response").GetProperty("data");
        Assert.True(data.GetProperty("loggedin").GetBoolean());
        Assert.Equal("admin", data.GetProperty("username").GetString());
        Assert.Equal(HttpStatusCode.OK, adminPage.StatusCode);
        Assert.False(afterJson.RootElement.GetProperty("response").GetProperty("data").GetProperty("loggedin").GetBoolean());
        await factory.UpdateAsync(async db =>
            Assert.True((await db.Sessions.SingleAsync(s => s.Id == OrganizrImport.ImportedSessionId(token), Cancel)).Revoked));
    }

    [Fact]
    public async Task The_sign_in_settings_page_opens_for_co_admins_but_only_admins_see_the_api_key()
    {
        using var coAdmin = await _fixture.Factory.SignedInClientAsync(await _fixture.AddUserAsync("settings-coadmin", null, GroupLevels.CoAdmin));
        using var admin = await _fixture.Factory.SignedInClientAsync(await _fixture.AddUserAsync("settings-admin", null, GroupLevels.Admin));

        using var coAdminPage = await coAdmin.GetAsync(new Uri("/admin/signin", UriKind.Relative), Cancel);
        using var adminPage = await admin.GetAsync(new Uri("/admin/signin", UriKind.Relative), Cancel);
        var coAdminHtml = await coAdminPage.Content.ReadAsStringAsync(Cancel);
        var adminHtml = await adminPage.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, coAdminPage.StatusCode);
        Assert.Contains("Sign-in page", coAdminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Generate a new API key", coAdminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Check passwords against", coAdminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Lookup account password", coAdminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Other hosts people may return to", coAdminHtml, StringComparison.Ordinal);
        Assert.Contains("Only admins can change how passwords are checked", coAdminHtml, StringComparison.Ordinal);
        Assert.Contains("Generate a new API key", adminHtml, StringComparison.Ordinal);
        Assert.Contains("Check passwords against", adminHtml, StringComparison.Ordinal);
        Assert.Contains("Lookup account password", adminHtml, StringComparison.Ordinal);
        Assert.Contains("this host only", adminHtml, StringComparison.Ordinal);
    }

    private async Task<(string Name, string Token)> LoginAsync(string username)
    {
        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", username), ("password", "Correct-horse-1"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return SigninFixture.FindCookie(response, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");
    }

    /// <summary>The user object, sent with only the compat cookie (as a reverse proxy would forward it).</summary>
    private async Task<JsonElement> TokenMeAsync(string cookieName, string token)
    {
        using var response = await SendWithCookieAsync(HttpMethod.Get, "/api/v2/token/me", cookieName, token);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        return json.RootElement.GetProperty("response").GetProperty("data").Clone();
    }

    private async Task<HttpResponseMessage> SendWithCookieAsync(HttpMethod method, string path, string cookieName, string token)
    {
        using var client = _fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Add("Cookie", $"{cookieName}={token}");
        return await client.SendAsync(request, Cancel);
    }

    private async Task<HttpResponseMessage> ValidateAsync(string token)
    {
        using var client = _fixture.Factory.AnonymousClient();
        return await client.PostAsync(new Uri("/api/v2/token/validate", UriKind.Relative), Form(("Token", token)), Cancel);
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
}
