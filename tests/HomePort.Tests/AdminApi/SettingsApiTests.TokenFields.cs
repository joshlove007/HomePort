using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.SelfService;
using HomePort.Web.Settings;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.AdminApi;

// What a token with admin:high may do with every field about signing in (TokenFields).
public sealed partial class SettingsApiTests
{
    private const string KeyA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string KeyB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string KeyC = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";

    private const string Flags = ""","giveAdminRights":true,"changesWhoSignsIn":true""";

    private static readonly Dictionary<string, (Type Type, string Flags)> TokenAreas = new()
    {
        ["sign-in"] = (typeof(SettingsApiEndpoints.SignInArea), ""),
        ["directory"] = (typeof(SettingsApiEndpoints.DirectoryArea), Flags),
        ["directory-groups"] = (typeof(SettingsApiEndpoints.DirectoryGroupsArea), ""","giveAdminRights":true"""),
        [Sso] = (typeof(SettingsApiEndpoints.SingleSignOnArea), Flags),
        [Generic] = (typeof(SettingsApiEndpoints.SingleSignOnProviderArea), Flags),
        ["recovery"] = (typeof(SettingsApiEndpoints.RecoveryArea), ""),
    };

    /// <summary>Changes a token with admin:high makes, one at least for each field it may change or make stricter.</summary>
    private static readonly (string Area, string Body)[] Allowed =
    [
        ("sign-in", """{"layout":"sso_only"}"""), ("sign-in", """{"title":"Hello"}"""), ("sign-in", """{"text":"Hi"}"""), ("sign-in", """{"resetUrl":"https://reset.example.com"}"""),
        ("sign-in", """{"resetText":"Lost it?"}"""), ("sign-in", """{"forgotUsernameUrl":"https://name.example.com"}"""), ("sign-in", """{"forgotUsernameText":"Name?"}"""),
        ("sign-in", """{"registerUrl":"https://join.example.com"}"""), ("sign-in", """{"registerText":"Join"}"""), ("sign-in", """{"newTab":false}"""),
        ("sign-in", """{"rememberMeDays":365}"""), ("sign-in", """{"rememberMeDefault":false}"""), ("sign-in", """{"maxLoginAttempts":100}"""),
        ("sign-in", """{"lockoutMs":60000}"""), ("sign-in", """{"lockoutMs":600000}"""), ("sign-in", """{"matchUserAgent":false}"""), ("sign-in", """{"matchUserIp":false}"""),
        ("sign-in", """{"organizrCookieForwardAuthOnly":false}"""), ("sign-in", """{"organizrCookieHostOnly":false}"""), ("sign-in", """{"retireLegacySessionCookie":false}"""),
        ("sign-in", """{"returnHosts":["*.example.com"]}"""),
        ("directory", """{"enabled":false}"""), ("directory", """{"mode":"external"}"""), ("directory", """{"hosts":["ldaps://other.example.com"]}"""), ("directory", """{"userPrefix":"A"}"""),
        ("directory", """{"userSuffix":"@example.com"}"""), ("directory", """{"bindUsername":"lookup"}"""), ("directory", """{"baseDn":"dc=example,dc=net"}"""), ("directory", """{"directoryType":"openLdap"}"""),
        ("directory", """{"useStartTls":true}"""), ("directory", """{"useSsl":true,"hosts":["ldaps://dc.example.com","ldaps://other.example.com"]}"""), ("directory", """{"verifyCertificate":true,"baseDn":"dc=example,dc=org"}"""),
        ("directory-groups", """{"enabled":false}"""), ("directory-groups", """{"mappings":{}}"""), ("directory-groups", """{"nestedGroups":true}"""),
        ("directory-groups", """{"defaultGroupId":4}"""), ("directory-groups", """{"denyWhenNoMatch":false}"""),
        (Sso, """{"enabled":false}"""), (Sso, """{"autoRedirect":true}"""), (Sso, """{"autoRedirectProvider":"ship"}"""), (Sso, """{"autoCreateUsers":false}"""),
        (Sso, """{"linkExistingUsers":false}"""), (Sso, """{"defaultGroupId":3}"""), (Sso, """{"groupClaim":"roles"}"""), (Sso, """{"groupMappings":{}}"""), (Sso, """{"groupMappingMode":"highest_privilege"}"""),
        (Sso, """{"updateGroupsOnLogin":false}"""),
        (Generic, """{"enabled":false}"""), (Generic, """{"name":"Id"}"""), (Generic, """{"tenantId":"other"}"""), (Generic, """{"clientId":"other"}"""), (Generic, """{"discoveryUrl":"https://other.example.com/"}"""),
        (Generic, """{"clientAuth":""}"""), (Generic, """{"clientSecretExpires":"2030-01-31"}"""), (Generic, """{"scopes":["openid"]}"""), (Generic, """{"groupClaim":"roles"}"""), (Generic, """{"groupMappings":{}}"""),
        (Generic, """{"updateGroupsOnLogin":"off"}"""), (Generic, """{"trustUsernames":true}"""), (Generic, """{"linkAdmins":true}"""), (Generic, """{"idTokenOnly":true}"""),
        (Generic, $$"""{"pinnedKeys":["{{KeyA}}"]}"""), (Generic, """{"twoFactor":"everyone"}"""), (Generic, """{"signOutAtProvider":false}"""), (Generic, """{"backChannelLogout":false}"""),
        (Generic, """{"frontChannelLogout":false}"""), (Generic, """{"recheckHours":1}"""), (Generic, """{"recheckHours":8760}"""),
        ("recovery", """{"recoveryEnabled":true}"""), ("recovery", """{"recoveryForAdmins":false,"recoveryText":"No"}"""), ("recovery", """{"recoveryText":"Ask"}"""), ("recovery", """{"registration":"open"}"""), ("recovery", """{"registrationGroupId":4}"""),
        ("recovery", """{"registrationVerifyEmail":false}"""), ("recovery", """{"passwordPortalUrl":"https://portal.example.com"}"""), ("recovery", """{"passwordPortalName":"Portal"}"""),
        ("recovery", """{"passwordPortalForgot":"/forgot"}"""), ("recovery", """{"passwordPortalChange":"/change"}"""), ("recovery", """{"passwordPortalRegister":"/join"}"""), ("recovery", """{"passwordExpiryNoticeDays":7}"""),
    ];

    /// <summary>Changes only a person makes, one at least for each field that isn't free; <c>Before</c> is what's stored first, over the usual.</summary>
    private static readonly (string Area, string Body, string Before)[] OnlyAPerson =
    [
        ("sign-in", """{"lockoutMs":0}""", "{}"), ("sign-in", """{"lockoutMs":1}""", "{}"), ("sign-in", """{"lockoutMs":59999}""", "{}"), ("sign-in", """{"lockoutMs":10000}""", """{"lockoutMs":20000}"""),
        ("directory", """{"useSsl":false,"hosts":["ldap://dc.example.com"]}""", "{}"), ("directory", """{"verifyCertificate":false}""", "{}"),
        ("directory", """{"useStartTls":false}""", """{"useSsl":false,"useStartTls":true,"hosts":["ldap://dc.example.com"]}"""),
        (Generic, """{"clientAuth":"none"}""", "{}"), (Generic, """{"clientAuth":"none"}""", """{"clientAuth":""}"""),
        (Generic, """{"clientSecretFile":"file:/run/secrets/other"}""", "{}"), (Generic, """{"trustProviderTwoFactor":false}""", """{"trustProviderTwoFactor":true}"""),
        (Generic, """{"trustProviderTwoFactor":true}""", """{"trustProviderTwoFactor":false}"""), (Generic, """{"twoFactorAcr":"mfa"}""", "{}"),
        (Generic, """{"pinnedKeys":[]}""", "{}"), (Generic, """{"pinnedKeys":null}""", "{}"), (Generic, """{"pinnedKeys":[" "]}""", "{}"), (Generic, $$"""{"pinnedKeys":["{{KeyC}}"]}""", "{}"),
        (Generic, $$"""{"pinnedKeys":["{{KeyA}}","{{KeyC}}"]}""", "{}"), (Generic, $$"""{"pinnedKeys":["{{KeyA}}","{{KeyB}}","{{KeyC}}"]}""", "{}"), (Generic, $$"""{"pinnedKeys":["{{KeyA}}"]}""", """{"pinnedKeys":[]}"""),
        (Generic, """{"pinnedKeys":[]}""", """{"enabled":false}"""),
        (Generic, """{"twoFactor":"none"}""", "{}"), (Generic, """{"twoFactor":"none"}""", """{"twoFactor":"everyone"}"""), (Generic, """{"twoFactor":"admins"}""", """{"twoFactor":"everyone"}"""),
        (Generic, """{"twoFactor":"none"}""", """{"enabled":false}"""), (Generic, """{"recheckHours":0}""", "{}"),
        ("recovery", """{"recoveryForAdmins":true}""", """{"recoveryForAdmins":false}"""), ("recovery", """{"recoveryForAdmins":true}""", """{"recoveryEnabled":true,"recoveryForAdmins":false}"""),
        ("recovery", """{"recoveryEnabled":true}""", """{"recoveryEnabled":false,"recoveryForAdmins":true}"""),
    ];

    private static IEnumerable<string> Named(string body) => JsonElement.Parse(body).EnumerateObject().Select(field => field.Name);

    [Fact]
    public void Every_field_about_signing_in_has_a_decision_for_tokens_and_a_test()
    {
        Assert.Equal(TokenAreas.Values.Select(a => a.Type).ToHashSet(), TokenFields.Areas.Keys.ToHashSet());
        foreach (var (area, (type, _)) in TokenAreas)
        {
            var fields = TokenFields.Of(type).Select(field => field.Name).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(fields, TokenFields.Areas[type].Select(field => field.Name).Order(StringComparer.Ordinal));
            foreach (var field in TokenFields.Areas[type])
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(field.Name);
                Assert.True(field.May == TokenMay.Change || OnlyAPerson.Any(c => c.Area == area && Named(c.Body).Contains(name)), $"{area} {name}: nothing is refused");
                Assert.True(field.May == TokenMay.Nothing || Allowed.Any(c => c.Area == area && Named(c.Body).Contains(name)), $"{area} {name}: nothing is allowed");
            }
        }
    }

    [Theory]
    [InlineData("sign-in")]
    [InlineData("directory")]
    [InlineData("directory-groups")]
    [InlineData(Sso)]
    [InlineData(Generic)]
    [InlineData("recovery")]
    public async Task A_token_changes_what_it_may_and_leaves_the_rest_to_a_person(string area)
    {
        var (token, _, _) = await SignInTokenAsync(high: true);
        List<string> wrong = [];
        foreach (var (body, before, refused) in Allowed.Where(c => c.Area == area).Select(c => (c.Body, Before: "{}", Refused: false))
            .Concat(OnlyAPerson.Where(c => c.Area == area).Select(c => (c.Body, c.Before, Refused: true))))
        {
            await StoreAsync(area, before);
            var (_, etag) = await GetAsync(area, token);

            // The flags say it's meant, which doesn't help here.
            using var response = await PatchAsync(area, token, body[..^1] + TokenAreas[area].Flags + "}", etag);

            var answer = await response.Content.ReadAsStringAsync(Cancel);
            var kept = etag == (await GetAsync(area, token)).ETag;
            if (refused ? response.StatusCode != HttpStatusCode.Forbidden || !answer.Contains("auth.not-for-tokens", StringComparison.Ordinal) || !kept : response.StatusCode != HttpStatusCode.OK || kept)
            {
                wrong.Add($"{area} {body} over {before}: {response.StatusCode}, {(kept ? "not saved" : "saved")}, {answer}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public void A_field_nobody_decided_about_is_refused()
    {
        var error = TokenFields.Refusal(new UndecidedArea(), new UndecidedArea { Anything = true });

        Assert.Equal("auth.not-for-tokens", error?.Code);
        Assert.Null(TokenFields.Refusal(new UndecidedArea(), new UndecidedArea()));
    }

    [Fact]
    public void There_is_no_import_or_restore_of_settings_for_a_token()
    {
        var routes = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(route => route.RoutePattern.RawText ?? string.Empty)
            .Where(route => route.Contains("api/", StringComparison.Ordinal) && (route.Contains("import", StringComparison.OrdinalIgnoreCase) || route.Contains("restore", StringComparison.OrdinalIgnoreCase)));

        // Apps for the gate, from another proxy's rules.
        Assert.Equal(["api/admin/v1/gate/import"], routes.Select(route => route.TrimStart('/')).Distinct());
    }

    [Fact]
    public async Task A_token_is_asked_about_admin_rights_while_HomePort_follows_SHIP_too()
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("ship"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://ship.example.com/.well-known/openid-configuration"}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        await _factory.UpdateAsync(db =>
            new SettingsStore(db, TimeProvider.System).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = "https://ship.example.com" }, Cancel));
        var (token, _, _) = await SignInTokenAsync(high: true);

        foreach (var (area, body) in new[]
        {
            (Generic, """{"linkAdmins":true}"""), (Generic, """{"groupMappings":{"owners":0}}"""), (Sso, """{"groupMappings":{"owners":1}}"""), (Sso, """{"defaultGroupId":1}"""),
        })
        {
            var (_, etag) = await GetAsync(area, token);
            using var asked = await PatchAsync(area, token, body, etag);
            await AssertRefusedAsync(asked, HttpStatusCode.Conflict, "signin.gives-admin-rights");
            Assert.Equal(etag, (await GetAsync(area, token)).ETag);
        }
    }

    [Fact]
    public async Task Unreadable_single_sign_on_settings_are_answered_as_that_when_the_tokens_admin_is_checked()
    {
        const string Broken = """{"enabled":"perhaps"}""";
        var (token, _, owner) = await SignInTokenAsync(high: true);
        var (_, etag) = await GetAsync("sign-in", token);
        // Only single sign-on is left as their second step.
        await _factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "generic", Issuer = "https://id.example.com", Subject = "sub-alex", UserId = owner.Id, Linked = DateTime.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().RemoveAsync(PasswordSignIn.TotpSecretName(owner.Id), Cancel);
        }

        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), Broken);

        using var refused = await PatchAsync("sign-in", token, """{"title":"Hello"}""", etag);

        await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "settings.unreadable");
        Assert.Equal(Broken, await RawAsync(OidcProviderSettings.SectionFor("generic")));
        Assert.Null(await RawAsync(SigninSettings.Section));
    }

    private async Task StoreAsync(string area, string change)
    {
        await SaveRawAsync(SigninSettings.Section, Merged("""
            {"maxLoginAttempts":5,"lockoutMs":120000,"matchUserAgent":true,"matchUserIp":true,"organizrCookieForwardAuthOnly":true,"organizrCookieHostOnly":true,"retireLegacySessionCookie":true}
            """, area == "sign-in" ? change : "{}"));
        await SaveRawAsync(LdapSettings.Section, Merged("""
            {"enabled":true,"mode":"both","hosts":["ldaps://dc.example.com"],"useSsl":true,"verifyCertificate":true,"directoryType":"activeDirectory","baseDn":"dc=example,dc=com",
             "groups":{"enabled":true,"mappings":{"Staff":4},"denyWhenNoMatch":true}}
            """, area == "directory" ? change : "{}"));
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true,"autoCreateUsers":true,"linkExistingUsers":true,"updateGroupsOnLogin":true,"groupMappings":{"owners":0}}""");
        // For the layout nobody says whether it needs a client secret: without the one it needs, it couldn't be all there is.
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), Merged($$"""
            {"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com/.well-known/openid-configuration","clientAuth":"{{(area == "sign-in" ? "" : "secret")}}","pinnedKeys":["{{KeyA}}","{{KeyB}}"],"twoFactor":"admins",
             "groupMappings":{"friends":4},"signOutAtProvider":true,"backChannelLogout":true,"frontChannelLogout":true,"recheckHours":5}
            """, area == Generic ? change : "{}"));
        await SaveRawAsync(SelfServiceSettings.Section, Merged("""{"recoveryEnabled":false,"recoveryForAdmins":false,"registrationVerifyEmail":true}""", area == "recovery" ? change : "{}"));
    }

    private static string Merged(string json, string change)
    {
        var merged = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        foreach (var (name, value) in System.Text.Json.Nodes.JsonNode.Parse(change)!.AsObject())
        {
            merged[name] = value?.DeepClone();
        }

        return merged.ToJsonString();
    }

    private sealed class UndecidedArea
    {
        public bool Anything { get; set; }
    }
}
