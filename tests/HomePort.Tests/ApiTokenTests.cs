using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

public sealed class ApiTokenTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public ApiTokenTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<(string Token, int Id, User Owner)> CreateAsync(params string[] scopes)
    {
        var owner = await _factory.AddUserAsync(Unique("tok-admin"), GroupLevels.Admin);
        var (token, id) = await CreateForAsync(owner, scopes);
        return (token, id, owner);
    }

    private async Task<(string Token, int Id)> CreateForAsync(User owner, params string[] scopes)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var (created, error) = await Confirmed.TokenAsync(scope.ServiceProvider, owner, Unique("script"), ApiTokenRules.DefaultDays, scopes, Cancel);
        Assert.Null(error);
        return (created!.Token, created.Id);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string? token, string? address = null, bool tokenHeader = false)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (method == HttpMethod.Put)
        {
            request.Content = JsonContent.Create(new { title = "HomePort" });
        }

        if (token is not null)
        {
            if (tokenHeader)
            {
                request.Headers.Add("Token", token);
            }
            else
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }
        }

        request.Headers.Add(HomePortFactory.RemoteAddressHeader, address ?? "198.51.100.1");
        return request;
    }

    private async Task<HttpStatusCode> StatusAsync(HttpMethod method, string path, string? token, string? address = null)
    {
        using var client = _factory.AnonymousClient();
        using var response = await client.SendAsync(Request(method, path, token, address), Cancel);
        return response.StatusCode;
    }

    // Tautulli's names list needs level 1 before anything else, so getting past 401 means the token counted.
    private const string HomepageAdminRead = "/api/v2/homepage/tautulli/names";

    [Theory]
    [InlineData(ApiTokenScopes.ConfigRead, "GET /api/v2/config", true)]
    [InlineData(ApiTokenScopes.ConfigRead, "GET /api/v2/config/title", true)]
    [InlineData(ApiTokenScopes.ConfigRead, "GET /api/v2/config/search/title", true)]
    [InlineData(ApiTokenScopes.ConfigRead, "PUT /api/v2/config", false)]
    [InlineData(ApiTokenScopes.ConfigRead, "GET /api/v2/auth/0", false)]
    [InlineData(ApiTokenScopes.ConfigRead, "GET " + HomepageAdminRead, false)]
    [InlineData(ApiTokenScopes.ConfigWrite, "PUT /api/v2/config", true)]
    [InlineData(ApiTokenScopes.ConfigWrite, "GET /api/v2/config", false)]
    [InlineData(ApiTokenScopes.HomepageRead, "GET " + HomepageAdminRead, true)]
    [InlineData(ApiTokenScopes.HomepageRead, "GET /api/v2/config", false)]
    [InlineData(ApiTokenScopes.HomepageRead, "GET /api/v2/auth/0", false)]
    [InlineData(ApiTokenScopes.ForwardAuth, "GET /api/v2/auth/0", true)]
    [InlineData(ApiTokenScopes.ForwardAuth, "POST /api/v2/organizr-auth/0", true)]
    [InlineData(ApiTokenScopes.ForwardAuth, "GET /api/v2/auth-0", true)]
    [InlineData(ApiTokenScopes.ForwardAuth, "GET /api/v2/config", false)]
    [InlineData(ApiTokenScopes.ForwardAuth, "GET /api/v2/tabs", false)]
    [InlineData(ApiTokenScopes.Admin, "GET /api/v2/config", true)]
    [InlineData(ApiTokenScopes.Admin, "PUT /api/v2/config", true)]
    [InlineData(ApiTokenScopes.Admin, "GET /api/v2/auth/0", true)]
    [InlineData(ApiTokenScopes.Admin, "GET " + HomepageAdminRead, true)]
    [InlineData(ApiTokenScopes.Admin, "GET /api/v2/tabs", true)]
    public async Task A_token_acts_only_on_the_routes_its_scope_covers(string scope, string route, bool allowed)
    {
        var (token, _, _) = await CreateAsync(scope);
        var parts = route.Split(' ');
        using var client = _factory.AnonymousClient();

        using var withToken = await client.SendAsync(Request(new HttpMethod(parts[0]), parts[1], token), Cancel);
        using var without = await client.SendAsync(Request(new HttpMethod(parts[0]), parts[1], null), Cancel);
        var body = await withToken.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
        if (allowed)
        {
            Assert.NotEqual(HttpStatusCode.Unauthorized, withToken.StatusCode);
        }
        else
        {
            // Exactly what a caller without a token gets.
            Assert.Equal(HttpStatusCode.Unauthorized, withToken.StatusCode);
            Assert.Equal(await without.Content.ReadAsStringAsync(Cancel), body);
        }
    }

    [Fact]
    public async Task The_token_header_works_too_and_forward_auth_names_the_token()
    {
        var (token, id, _) = await CreateAsync(ApiTokenScopes.ForwardAuth);
        var name = await _factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.Name).SingleAsync(Cancel));
        using var client = _factory.AnonymousClient();

        using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/v2/auth/0", token, tokenHeader: true), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("API token: " + name, response.Headers.GetValues("X-Organizr-User").Single());
        Assert.False(response.Headers.Contains("Remote-User"));
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task The_native_forward_auth_check_and_pages_ignore_tokens()
    {
        var (token, _, _) = await CreateAsync(ApiTokenScopes.Admin);

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/auth/check?group=0", token));
        using var client = _factory.AnonymousClient();
        using var page = await client.SendAsync(Request(HttpMethod.Get, "/admin/api-tokens", token), Cancel);
        Assert.NotEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.False(page.Headers.Contains("Set-Cookie"));

        using var api = await client.SendAsync(Request(HttpMethod.Get, "/api/v2/config", token), Cancel);
        Assert.Equal(HttpStatusCode.OK, api.StatusCode);
        Assert.False(api.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task The_nas_rotation_script_can_use_a_config_write_token_and_the_change_is_audited_under_its_name()
    {
        var (token, id, _) = await CreateAsync(ApiTokenScopes.ConfigWrite);
        var name = await _factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.Name).SingleAsync(Cancel));
        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative))
        {
            Content = JsonContent.Create(new { oidcEntraClientSecret = "synthetic-rotated-secret", oidcEntraClientSecretExpires = "2027-06-30" }),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        (await SendAsync(client, request)).AssertSuccess("Config items updated");

        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.Equal("synthetic-rotated-secret", await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(OidcProviderSettings.SecretName("entra"), Cancel));
        var audit = await _factory.AuditAsync("config.update");
        Assert.Contains(audit, a => a.Username == "API token: " + name && a.UserId is null && a.Detail!.Contains("oidcEntraClientSecret", StringComparison.Ordinal));
        Assert.DoesNotContain(audit, a => a.Detail!.Contains("synthetic", StringComparison.Ordinal));
    }

    private async Task<CompatResult> PutConfigAsync(string token, string key, string value)
    {
        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative))
        {
            Content = JsonContent.Create(new System.Text.Json.Nodes.JsonObject { [key] = value }),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return await SendAsync(client, request);
    }

    [Theory]
    [InlineData("organizrAPI", "refusedrefused012345")]
    [InlineData("organizrHash", "synthetic-hash")]
    [InlineData("authBackend", "ldap")]
    [InlineData("authBackendHost", "ldaps://dc.example.test")]
    [InlineData("ldapBindPassword", "synthetic-bind")]
    [InlineData("oidcEntraClientId", "00000000-0000-0000-0000-000000000001")]
    [InlineData("oidcGroupMappings", """{"everyone":0}""")]
    [InlineData("registrationPassword", "synthetic-register")]
    [InlineData("plexURL", "https://plex.example.test")]
    [InlineData("plexDisableCertCheck", "true")]
    [InlineData("calendariCal", "https://ical.example.test/a.ics")]
    [InlineData("homepageDonateSecretToken", "synthetic-stripe")]
    [InlineData("someNewTokenKey", "synthetic-unknown")]
    [InlineData("speedtestURL", "https://speed.example.test")]
    [InlineData("loginResetUrl", "https://reset.example.test")]
    [InlineData("loginRegisterUrl", "https://register.example.test")]
    [InlineData("loginForgotUsernameUrl", "https://username.example.test")]
    [InlineData("homepagePlexAuth", "999")]
    [InlineData("homepagePlexEnabled", "true")]
    [InlineData("SPEEDTEST-Auth-include", "999")]
    [InlineData("sandbox", "allow-same-origin allow-scripts")]
    [InlineData("oidcAutoRedirect", "true")]
    public async Task A_config_write_token_cant_change_sign_in_trust_or_the_api_key(string key, string value)
    {
        var (token, _, _) = await CreateAsync(ApiTokenScopes.ConfigWrite);
        var before = await _factory.QueryAsync(db => db.Secrets.CountAsync(Cancel));

        var result = await PutConfigAsync(token, key, value);

        result.AssertError(HttpStatusCode.UnprocessableEntity, $"{key} can't be changed with this token");
        Assert.Equal(before, await _factory.QueryAsync(db => db.Secrets.CountAsync(Cancel)));
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.NotEqual(value, await scope.ServiceProvider.GetRequiredService<CompatKeys>().GetApiKeyAsync(Cancel));
    }

    [Theory]
    [InlineData("organizrAPI", "abcdefghij0123456789")]
    [InlineData("authBackend", "ldap")]
    public async Task An_admin_token_writes_addresses_but_leaves_sign_in_and_the_api_key_to_a_person(string key, string value)
    {
        var (token, _, _) = await CreateAsync(ApiTokenScopes.Admin);

        (await PutConfigAsync(token, "speedtestURL", "https://speed.example.test")).AssertSuccess("Config items updated");
        (await PutConfigAsync(token, key, value)).AssertError(HttpStatusCode.Forbidden, $"{key} can't be changed with the API key or an API token. An Admin changes it on HomePort's admin pages, or here signed in, with current_password.");

        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.NotEqual(value, await scope.ServiceProvider.GetRequiredService<CompatKeys>().GetApiKeyAsync(Cancel));
    }

    [Fact]
    public async Task No_token_changes_how_people_sign_in_through_the_config_but_its_words_and_redirect()
    {
        string[] sections = ["signin", "signin.selfservice", "ldap", "oidc", "oidc.entra", "oidc.synology"];
        var (admin, _, _) = await CreateAsync(ApiTokenScopes.Admin);
        Task<List<string>> StoredAsync() => _factory.QueryAsync(db => db.Settings.Where(s => sections.Contains(s.Name)).OrderBy(s => s.Name).Select(s => s.Name + s.Json).ToListAsync(Cancel));
        var before = await StoredAsync();
        foreach (var rule in HomePort.Import.SettingsMap.Settings.Where(rule => sections.Contains(rule.Section) && !Web.Settings.ConfigUpdate.ScopedTokenMay(rule.Key) &&
            rule.Property is not ("autoRedirect" or "autoRedirectProvider")))
        {
            var value = rule.Kind switch
            {
                HomePort.Import.ValueKind.Flag => rule.Default is true ? "false" : "true",
                HomePort.Import.ValueKind.Number => "1",
                HomePort.Import.ValueKind.JsonObject => """{"Staff":4}""",
                _ => "changed",
            };
            var result = await PutConfigAsync(admin, rule.Key, value);
            Assert.True(result.Status is HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict, $"{rule.Key}: {result.Status}");
        }

        Assert.Equal(before, await StoredAsync());
        // What only a person loosens isn't among the keys at all, or is refused.
        (await PutConfigAsync(admin, "loginLockout", "0")).AssertError(HttpStatusCode.Forbidden,
            "loginLockout can't be changed with the API key or an API token. An Admin changes it on HomePort's admin pages, or here signed in, with current_password.");
        foreach (var property in new[] { "twoFactor", "pinnedKeys", "clientAuth", "recheckHours", "trustProviderTwoFactor", "twoFactorAcr", "clientSecretFile", "recoveryForAdmins", "recoveryEnabled" })
        {
            Assert.DoesNotContain(HomePort.Import.SettingsMap.Settings, rule => sections.Contains(rule.Section) && rule.Property == property);
        }
    }

    [Fact]
    public void Every_key_a_config_write_token_may_change_is_a_real_credential_or_harmless_setting()
    {
        Assert.All(Web.Settings.ConfigUpdate.TokenSecrets, name => Assert.Contains(HomePort.Import.SettingsMap.Secrets, rule => rule.Name == name));
        Assert.All(Web.Settings.ConfigUpdate.TokenProperties, property =>
            Assert.Contains(HomePort.Import.SettingsMap.Settings, rule => $"{rule.Section}.{rule.Property}" == property));
        var allowed = HomePort.Import.SettingsMap.Settings.Select(rule => rule.Key).Where(Web.Settings.ConfigUpdate.ScopedTokenMay).ToList();
        Assert.DoesNotContain(allowed, key => key.Contains("url", StringComparison.OrdinalIgnoreCase) || key.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                                              key.Contains("enabled", StringComparison.OrdinalIgnoreCase) || key.Contains("group", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_config_write_token_rotates_widget_and_app_sign_on_keys_but_not_their_addresses()
    {
        var (token, _, _) = await CreateAsync(ApiTokenScopes.ConfigWrite);

        (await PutConfigAsync(token, "tautulliApikey", "synthetic-tautulli-key")).AssertSuccess("Config items updated");
        (await PutConfigAsync(token, "oidcSynologyClientSecret", "synthetic-synology-secret")).AssertSuccess("Config items updated");
        (await PutConfigAsync(token, "loginResetText", "Forgot it?")).AssertSuccess("Config items updated");
        (await PutConfigAsync(token, "homepageOrderplexrecent", "5")).AssertSuccess("Config items updated");
        (await PutConfigAsync(token, "tautulliURL", "https://elsewhere.example.test")).AssertError(HttpStatusCode.UnprocessableEntity, "tautulliURL can't be changed with this token");
    }

    [Fact]
    public async Task A_config_read_token_sees_secrets_and_check_ids_masked()
    {
        const string CheckId = "0b1c2d3e-0000-4000-8000-00000000abcd";
        var (token, _, _) = await CreateAsync(ApiTokenScopes.ConfigRead);
        var (adminToken, _, _) = await CreateAsync(ApiTokenScopes.Admin);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
            await services.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName("entra"), "synthetic-entra-secret", Cancel);
            await services.GetRequiredService<SettingsStore>().SaveAsync(
                Web.Plugins.HealthChecks.HealthChecksPluginSettings.Section,
                new Web.Plugins.HealthChecks.HealthChecksPluginSettings
                {
                    Enabled = true,
                    Items = $$"""[{"name":"Plex","uuid":"{{CheckId}}","internalURL":"http://plex.example.test/","enabled":true}]""",
                },
                Cancel);
        }

        string apiKey;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            apiKey = (await scope.ServiceProvider.GetRequiredService<CompatKeys>().GetApiKeyAsync(Cancel))!;
        }

        using var client = _factory.AnonymousClient();
        using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/v2/config", token), Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var data = System.Text.Json.JsonElement.Parse(text).GetProperty("response").GetProperty("data");
        using var adminResponse = await client.SendAsync(Request(HttpMethod.Get, "/api/v2/config", adminToken), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SecretStore.Masked, data.GetProperty("organizrAPI").GetString());
        Assert.Equal(SecretStore.Masked, data.GetProperty("oidcEntraClientSecret").GetString());
        Assert.DoesNotContain(apiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-entra-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain(CheckId, text, StringComparison.Ordinal);
        Assert.Contains(CheckId, await adminResponse.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Expired_and_revoked_tokens_are_refused_and_audited()
    {
        var (expired, expiredId, _) = await CreateAsync(ApiTokenScopes.ConfigRead);
        var (revoked, revokedId, owner) = await CreateAsync(ApiTokenScopes.ConfigRead);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", expired, "198.51.100.20"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", revoked, "198.51.100.20"));

        await _factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == expiredId).ExecuteUpdateAsync(t => t.SetProperty(x => x.Expires, DateTime.UtcNow.AddSeconds(-1)), Cancel));
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            Assert.Null(await ApiTokenRules.RevokeAsync(db, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null), TimeProvider.System, revokedId, Cancel));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/api/v2/config", expired, "198.51.100.20"));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/api/v2/config", revoked, "198.51.100.20"));
        var refused = await _factory.AuditAsync("apitoken.refused");
        Assert.Contains(refused, a => a.Detail!.StartsWith($"API token {expiredId} ", StringComparison.Ordinal) && a.Detail.EndsWith(": expired", StringComparison.Ordinal));
        var revokedEntry = Assert.Single(refused, a => a.Detail!.StartsWith($"API token {revokedId} ", StringComparison.Ordinal) && a.Detail.EndsWith(": revoked", StringComparison.Ordinal));
        Assert.Equal((owner.Id, owner.Username, $"api:{revokedId}"), (revokedEntry.UserId, revokedEntry.Username, revokedEntry.Via));
        var revoke = Assert.Single(await _factory.AuditAsync("apitoken.revoke"), a => a.Detail!.StartsWith($"API token {revokedId} ", StringComparison.Ordinal));
        Assert.Equal(owner.Id, revoke.UserId);
    }

    [Fact]
    public async Task A_token_stops_working_once_its_owner_is_no_longer_an_admin()
    {
        var (token, _, owner) = await CreateAsync(ApiTokenScopes.ConfigRead);

        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == owner.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Cancel));

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/api/v2/config", token, "198.51.100.21"));
    }

    [Theory]
    [InlineData("::ffff:192.0.2.0/120", "192.0.2.7", true)]
    [InlineData("::ffff:192.0.2.0/120", "::ffff:192.0.2.7", true)]
    [InlineData("192.0.2.0/24", "::ffff:192.0.2.7", true)]
    [InlineData("::ffff:192.0.2.0/120", "198.51.100.7", false)]
    [InlineData("192.0.2.0/24", "2001:db8::7", false)]
    public void Allowed_networks_match_an_ipv4_client_however_either_side_writes_it(string networks, string client, bool allowed) =>
        Assert.Equal(allowed, ApiTokenAuth.AllowedFrom(networks, IPAddress.Parse(client)));

    [Theory]
    [InlineData(ApiTokenScopes.Admin, true, false)]
    [InlineData(ApiTokenScopes.ConfigRead, true, false)]
    [InlineData(ApiTokenScopes.Admin, false, true)]
    public async Task A_locked_or_disabled_owners_tokens_stop_working_like_their_sessions(string scope, bool locked, bool disabled)
    {
        var (token, id, owner) = await CreateAsync(scope);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", token, "198.51.100.22"));

        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == owner.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Locked, locked).SetProperty(x => x.Disabled, disabled), Cancel));

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/api/v2/config", token, "198.51.100.22"));
        Assert.Contains(await _factory.AuditAsync("apitoken.refused"), a => a.Detail!.StartsWith($"API token {id} ", StringComparison.Ordinal));

        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == owner.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Locked, false).SetProperty(x => x.Disabled, false), Cancel));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", token, "198.51.100.22"));
    }

    [Fact]
    public async Task Every_token_in_use_is_listed_however_many_have_ended_and_ended_ones_can_be_cleared()
    {
        var owner = await _factory.AddUserAsync(Unique("tok-list"), GroupLevels.Admin);
        var asOwner = new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null);
        var (old, oldId) = await CreateForAsync(owner, ApiTokenScopes.ConfigRead);
        var ended = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            ended.Add((await CreateForAsync(owner, ApiTokenScopes.ConfigRead)).Id);
        }

        await _factory.UpdateAsync(async db =>
        {
            Assert.Null(await ApiTokenRules.RevokeAsync(db, asOwner, TimeProvider.System, ended[0], Cancel));
            Assert.Null(await ApiTokenRules.RevokeAsync(db, asOwner, TimeProvider.System, ended[1], Cancel));
            await db.ApiTokens.Where(t => t.Id == ended[2]).ExecuteUpdateAsync(t => t.SetProperty(x => x.Expires, DateTime.UtcNow.AddMinutes(-1)), Cancel);
        });

        var list = await _factory.QueryAsync(db => ApiTokenRules.ListAsync(db, DateTime.UtcNow, endedLimit: 1, Cancel));
        Assert.Contains(list.Active, row => row.Id == oldId);
        Assert.DoesNotContain(list.Active, row => ended.Contains(row.Id));
        Assert.Single(list.Ended);
        Assert.True(list.EndedCount >= 3);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var coAdmin = new CurrentUser(owner.Id, owner.Username, GroupLevels.CoAdmin, null);
            Assert.Equal(StatusCodes.Status403Forbidden, (await ApiTokenRules.ClearEndedAsync(db, coAdmin, TimeProvider.System, Cancel)).Error?.Status);
            var (cleared, error) = await ApiTokenRules.ClearEndedAsync(db, asOwner, TimeProvider.System, Cancel);
            Assert.Null(error);
            Assert.True(cleared >= 3);
        }

        Assert.Empty(await _factory.QueryAsync(db => db.ApiTokens.Where(t => ended.Contains(t.Id)).ToListAsync(Cancel)));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", old, "198.51.100.23"));
        Assert.Contains(await _factory.AuditAsync("apitoken.clear"), a => a.UserId == owner.Id);
    }

    [Fact]
    public async Task Only_a_hash_is_stored_and_the_token_is_never_listed_logged_or_audited()
    {
        var (token, id, _) = await CreateAsync(ApiTokenScopes.ConfigRead, ApiTokenScopes.ConfigWrite);
        Assert.StartsWith("hp_", token, StringComparison.Ordinal);
        Assert.True(ApiTokenAuth.IsWellFormed(token));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", token));

        var row = await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == id, Cancel));
        Assert.Equal(ApiToken.HashOf(token), row.TokenHash);
        Assert.Equal("config:read config:write", row.Scopes);
        var rows = await _factory.QueryAsync(db => ApiTokenRules.ListAsync(db, DateTime.UtcNow, ApiTokenRules.EndedPageSize, Cancel));
        Assert.DoesNotContain(token, System.Text.Json.JsonSerializer.Serialize(rows), StringComparison.Ordinal);
        var audit = await _factory.QueryAsync(db => db.AuditLog.Select(a => a.Detail).ToListAsync(Cancel));
        Assert.DoesNotContain(audit, detail => detail != null && detail.Contains(token, StringComparison.Ordinal));
        Assert.DoesNotContain(_factory.Logs.Entries, entry => entry.Message.Contains(token, StringComparison.Ordinal));

        // Nothing in the database files holds the token itself.
        foreach (var path in new[] { _factory.DatabasePath, _factory.DatabasePath + "-wal" }.Where(File.Exists))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            await file.CopyToAsync(copy, Cancel);
            Assert.Equal(-1, ((ReadOnlySpan<byte>)copy.ToArray()).IndexOf(Encoding.UTF8.GetBytes(token[3..])));
        }
    }

    [Fact]
    public async Task The_list_shows_each_tokens_first_six_characters_and_notices_a_name_already_in_use()
    {
        var (token, id, _) = await CreateAsync(ApiTokenScopes.ConfigRead);

        var list = await _factory.QueryAsync(db => ApiTokenRules.ListAsync(db, DateTime.UtcNow, ApiTokenRules.EndedPageSize, Cancel));

        var row = Assert.Single(list.Active, r => r.Id == id);
        Assert.Equal(token[..6], row.Prefix);
        Assert.Equal(token[..6] + "…", row.Shown);
        Assert.True(ApiTokenRules.NameInUse(list.Active, $"  {row.Name.ToUpperInvariant()} "));
        Assert.False(ApiTokenRules.NameInUse(list.Active, "a name no token has"));
        Assert.False(ApiTokenRules.NameInUse(list.Active, "   "));
    }

    [Fact]
    public async Task Using_a_token_records_when_it_was_last_used()
    {
        var (token, id, _) = await CreateAsync(ApiTokenScopes.ConfigRead);
        Assert.Null(await _factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.LastUsed).SingleAsync(Cancel)));

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", token));
        await _factory.Services.GetRequiredService<ApiTokenUsage>().FlushAsync(Cancel);

        Assert.NotNull(await _factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.LastUsed).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task A_later_use_overwrites_a_last_use_from_a_clock_that_ran_ahead()
    {
        var (token, id, _) = await CreateAsync(ApiTokenScopes.ConfigRead);
        await _factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == id).ExecuteUpdateAsync(t => t.SetProperty(x => x.LastUsed, DateTime.UtcNow.AddDays(40)), Cancel));

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", token));
        await _factory.Services.GetRequiredService<ApiTokenUsage>().FlushAsync(Cancel);

        var used = await _factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.LastUsed).SingleAsync(Cancel));
        Assert.InRange(used!.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task With_no_tokens_the_page_says_so_without_an_empty_table()
    {
        using var factory = new HomePortFactory();
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("tok-empty", GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/admin/api-tokens", UriKind.Relative), Cancel);

        Assert.Contains("No API tokens in use", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Made by</", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_page_never_shows_a_token_after_it_was_made()
    {
        var (token, _, owner) = await CreateAsync(ApiTokenScopes.HomepageRead);
        using var client = await _factory.SignedInClientAsync(owner);

        var html = await client.GetStringAsync(new Uri("/admin/api-tokens", UriKind.Relative), Cancel);

        Assert.Contains("API tokens", html, StringComparison.Ordinal);
        Assert.Contains(ApiTokenScopes.HomepageRead, html, StringComparison.Ordinal);
        Assert.DoesNotContain(token, html, StringComparison.Ordinal);
        Assert.DoesNotContain(token[3..], html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rows_link_names_its_prefix_and_kind_and_its_end_date_reads_with_a_space()
    {
        var (token, id, owner) = await CreateAsync(ApiTokenScopes.ConfigRead);
        var expires = await _factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == id).Select(t => t.Expires).SingleAsync(Cancel));
        using var client = await _factory.SignedInClientAsync(owner);

        var html = await client.GetStringAsync(new Uri("/admin/api-tokens", UriKind.Relative), Cancel);

        // Its text is its accessible name: an aria-label would replace the prefix and kind with less.
        var link = Regex.Match(html, $"(?s)<a [^>]*href=\"/admin/api-tokens/{id}\".*?</a>").Value;
        Assert.DoesNotContain("aria-", link, StringComparison.Ordinal);
        Assert.Matches($"{Regex.Escape(token[..6])}(…|&#x2026;) (·|&#xB7;) Script$", Text(link));
        var row = html[html.IndexOf(link, StringComparison.Ordinal)..];
        Assert.Contains("ends " + expires.ToString("d MMM yyyy", CultureInfo.InvariantCulture), Text(row[..row.IndexOf("</tr>", StringComparison.Ordinal)]), StringComparison.Ordinal);

        static string Text(string markup) => Regex.Replace(Regex.Replace(markup, "<[^>]*>", string.Empty), @"\s+", " ").Trim();
    }

    [Fact]
    public async Task Only_admins_open_the_page_and_make_tokens_and_making_one_is_audited()
    {
        var coAdmin = await _factory.AddUserAsync(Unique("tok-co"), GroupLevels.CoAdmin);
        using var coAdminClient = await _factory.SignedInClientAsync(coAdmin);
        using var page = await coAdminClient.GetAsync(new Uri("/admin/api-tokens", UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var (none, refused) = await Confirmed.TokenAsync(scope.ServiceProvider, coAdmin, "x", 30, [ApiTokenScopes.Admin], Cancel);
        Assert.Null(none);
        Assert.Equal(StatusCodes.Status403Forbidden, refused?.Status);

        var admin = await _factory.AddUserAsync(Unique("tok-adm"), GroupLevels.Admin);
        Assert.NotNull((await Confirmed.TokenAsync(scope.ServiceProvider, admin, " ", 30, [ApiTokenScopes.Admin], Cancel)).Error);
        Assert.NotNull((await Confirmed.TokenAsync(scope.ServiceProvider, admin, "x", 0, [ApiTokenScopes.Admin], Cancel)).Error);
        Assert.NotNull((await Confirmed.TokenAsync(scope.ServiceProvider, admin, "x", ApiTokenRules.MaxDays + 1, [ApiTokenScopes.Admin], Cancel)).Error);
        Assert.NotNull((await Confirmed.TokenAsync(scope.ServiceProvider, admin, "x", 30, [], Cancel)).Error);
        Assert.NotNull((await Confirmed.TokenAsync(scope.ServiceProvider, admin, "x", 30, ["users:write"], Cancel)).Error);

        var name = Unique("rotation");
        var (created, error) = await Confirmed.TokenAsync(scope.ServiceProvider, admin, name, ApiTokenRules.MaxDays, [ApiTokenScopes.ConfigWrite], Cancel);
        Assert.Null(error);
        Assert.InRange(created!.Expires - DateTime.UtcNow, TimeSpan.FromDays(ApiTokenRules.MaxDays - 1), TimeSpan.FromDays(ApiTokenRules.MaxDays));
        var entry = Assert.Single(await _factory.AuditAsync("apitoken.create"), a => a.Detail!.Contains(name, StringComparison.Ordinal));
        Assert.Equal(admin.Id, entry.UserId);
        Assert.Contains("scopes config:write", entry.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(created.Token, entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_token_attempts_are_limited_per_address()
    {
        var (token, _, _) = await CreateAsync(ApiTokenScopes.ConfigRead);
        const string Guesser = "198.51.100.30";
        for (var i = 0; i < ApiTokenAuth.FailureLimit; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/api/v2/config", ApiTokenRules.Generate(), Guesser));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/api/v2/config", token, Guesser));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(HttpMethod.Get, "/api/v2/config", token, "198.51.100.31"));
    }

    [Fact]
    public async Task The_organizr_api_key_works_as_before_beside_tokens()
    {
        await CreateAsync(ApiTokenScopes.ConfigRead);
        string key;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            key = await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
        }

        using var client = _factory.AnonymousClient();
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/api/v2/config"), (HttpMethod.Put, "/api/v2/config"), (HttpMethod.Get, "/api/v2/auth/0"), (HttpMethod.Get, "/api/v2/tabs") })
        {
            using var response = await client.SendAsync(Request(method, path, key, tokenHeader: true), Cancel);
            Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var auth = await client.SendAsync(Request(HttpMethod.Get, "/api/v2/auth/0", key, tokenHeader: true), Cancel);
        Assert.Equal("Organizr API", auth.Headers.GetValues("X-Organizr-User").Single());
        // An hp_ value is never taken for the API key, and a bad one leaves the key's answer alone.
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(HttpMethod.Get, "/api/v2/config", "hp_" + key, "198.51.100.40"));
    }

    [Theory]
    [InlineData("/api/v2/config", "GET", ApiTokenScopes.ConfigRead, true)]
    [InlineData("/API/V2/Config/", "GET", ApiTokenScopes.ConfigRead, true)]
    [InlineData("/api/v2/configuration", "GET", ApiTokenScopes.ConfigRead, false)]
    [InlineData("/api/v2/config", "PUT", ApiTokenScopes.ConfigRead, false)]
    [InlineData("/api/v2/config/{item}", "PUT", ApiTokenScopes.ConfigWrite, false)]
    [InlineData("/api/v2/homepage/plex/streams", "GET", ApiTokenScopes.HomepageRead, true)]
    [InlineData("/api/v2/homepage/plex/metadata", "POST", ApiTokenScopes.HomepageRead, false)]
    [InlineData("/api/v2/homepage/donate", "GET", ApiTokenScopes.HomepageRead, false)]
    [InlineData("/api/v2/homepage/donate/{amount:long}", "GET", ApiTokenScopes.HomepageRead, false)]
    [InlineData("/auth/check", "GET", ApiTokenScopes.Admin, false)]
    [InlineData("/admin/api-tokens", "GET", ApiTokenScopes.Admin, false)]
    public void Scopes_are_matched_against_route_patterns(string pattern, string method, string scope, bool covered) =>
        Assert.Equal(covered, ApiTokenScopes.Covers([scope], pattern, method, forwardAuth: false));
}
