using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Settings;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.AdminApi;

// How people sign in: a scope of its own, admin:high for what decides who gets in, and what no token may do.
public sealed partial class SettingsApiTests
{
    private const string Sso = "single-sign-on";
    private const string Generic = "single-sign-on/generic";

    private const string ProviderSetUp = """
        {"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com/.well-known/openid-configuration","clientAuth":"secret","clientSecret":"made-up","changesWhoSignsIn":true}
        """;

    private const string DirectorySetUp = """
        {"hosts":["ldaps://dc.example.com"],"useSsl":true,"baseDn":"dc=example,dc=com","bindUsername":"lookup","bindPassword":"made-up","enabled":true,"mode":"both","changesWhoSignsIn":true}
        """;

    private static readonly string[] SignInScopes = [AgentScopes.Read, AgentScopes.SigninWrite, AgentScopes.SecretsWrite];

    [Theory]
    [InlineData("sign-in", """{"title":"Welcome","rememberMeDays":3,"returnHosts":["app.example.com","*.example.net"]}""", "rememberMeDays", "3")]
    [InlineData("directory", DirectorySetUp, "bindPasswordSet", "True")]
    [InlineData("directory-groups", """{"enabled":true,"mappings":{"Staff":4},"denyWhenNoMatch":true}""", "denyWhenNoMatch", "True")]
    [InlineData(Sso, """{"autoCreateUsers":false,"groupMappings":{"staff":4}}""", "groupMappings", """{"staff":4}""")]
    [InlineData(Generic, ProviderSetUp, "clientSecretSet", "True")]
    [InlineData("recovery", """{"registration":"password","registrationPassword":"made-up"}""", "registration", "password")]
    public async Task A_sign_in_change_sets_only_what_it_names_and_is_audited_with_the_token(string area, string body, string field, string expected)
    {
        var (token, id, _) = await SignInTokenAsync(high: true);
        var (before, etag) = await GetAsync(area, token);

        using var response = await PatchAsync(area, token, body, etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("made-up", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        var (after, newTag) = await GetAsync(area, token);
        Assert.Equal(response.Headers.ETag!.ToString(), newTag);
        Assert.Equal(expected, after.GetProperty(field).ToString());
        var sent = JsonElement.Parse(body).EnumerateObject().Select(f => f.Name).ToHashSet();
        Assert.All(before.EnumerateObject().Where(f => !sent.Contains(f.Name) && !f.Name.EndsWith("Set", StringComparison.Ordinal) && f.Name != "trustProviderTwoFactor"),
            f => Assert.Equal(f.Value.ToString(), after.GetProperty(f.Name).ToString()));

        // The token and the fields' names, never a value; everything else it wrote says it came from the API too.
        var entry = Assert.Single(await _factory.AuditAsync(SignInChanges.ByTokenAction));
        Assert.Equal($"api:{id}", entry.Via);
        Assert.StartsWith($"API token {id} 'sign-in script': {area} ", entry.Detail, StringComparison.Ordinal);
        Assert.All(sent.Except(["changesWhoSignsIn"]), name => Assert.Contains($"{area} {name}", entry.Detail, StringComparison.Ordinal));
        var all = await _factory.QueryAsync(db => db.AuditLog.AsNoTracking().ToListAsync(Cancel));
        Assert.All(all, a => Assert.Equal($"api:{id}", a.Via));
        Assert.All(all, a => Assert.DoesNotContain("made-up", a.Detail, StringComparison.Ordinal));
        Assert.DoesNotContain("example", entry.Detail, StringComparison.Ordinal);

        // Any change to a directory in use asks, and a password sent again is one.
        using var again = await PatchAsync(area, token, area == "directory" ? body[..^1] + ""","giveAdminRights":true}""" : body, newTag);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(area is "directory" or Generic or "recovery" ? 2 : 1, (await _factory.AuditAsync(SignInChanges.ByTokenAction)).Count);
    }

    [Theory]
    [InlineData("sign-in")]
    [InlineData("directory")]
    [InlineData("directory-groups")]
    [InlineData(Sso)]
    [InlineData(Generic)]
    [InlineData("recovery")]
    public async Task Sign_in_settings_need_their_own_scope_and_an_admin(string area)
    {
        var all = await TokenAsync(GroupLevels.Admin, [.. Everything, AgentScopes.ConfigPlan]);
        var (_, etag) = await GetAsync(area, all);
        using var refused = await PatchAsync(area, all, """{"enabled":true}""", etag);
        await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, "auth.scope");

        // An agent's token with the scope in its row doesn't work at all.
        using var agent = await SendAsync(HttpMethod.Get, area, await TokenAsync(GroupLevels.Admin, SignInScopes));
        Assert.Equal(HttpStatusCode.Unauthorized, agent.StatusCode);

        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("co-" + area.Replace('/', '-'), GroupLevels.CoAdmin));
        using var coAdmin = await client.GetAsync(Url(area), Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, coAdmin.StatusCode);
    }

    [Theory]
    [InlineData("sign-in", """{"maxLoginAttempts":50}""")]
    [InlineData("sign-in", """{"lockoutMs":120000}""")]
    [InlineData("sign-in", """{"rememberMeDays":300}""")]
    [InlineData("sign-in", """{"returnHosts":["*.example.com"]}""")]
    [InlineData("sign-in", """{"resetUrl":"https://reset.example.com"}""")]
    [InlineData("directory", """{"hosts":["ldaps://dc.example.com"]}""")]
    [InlineData("directory-groups", """{"enabled":true,"mappings":{"Staff":1}}""")]
    [InlineData(Sso, """{"enabled":true}""")]
    [InlineData(Sso, """{"groupMappings":{"staff":0},"enabled":true}""")]
    [InlineData(Generic, """{"name":"Id"}""")]
    [InlineData(Generic, """{"clientId":"other"}""")]
    [InlineData("recovery", """{"registration":"open"}""")]
    [InlineData("recovery", """{"registrationVerifyEmail":false}""")]
    public async Task What_decides_who_gets_in_needs_admin_high(string area, string body)
    {
        var (token, _, _) = await SignInTokenAsync(high: false);
        var (_, etag) = await GetAsync(area, token);

        using var refused = await PatchAsync(area, token, body, etag);

        await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, "auth.high-risk");
        Assert.Equal(etag, (await GetAsync(area, token)).ETag);
        Assert.Empty(await _factory.AuditAsync(SignInChanges.ByTokenAction));
    }

    [Theory]
    [InlineData("sign-in", """{"layout":"classic","title":"Hello","text":"Hi","resetText":"Lost it?","newTab":false}""")]
    [InlineData("directory-groups", """{"mappings":{"Staff":4}}""")]
    [InlineData(Sso, """{"autoRedirect":true,"autoRedirectProvider":"generic"}""")]
    [InlineData("recovery", """{"recoveryText":"Ask at the desk","passwordExpiryNoticeDays":7,"recoveryEnabled":false}""")]
    public async Task What_lets_nobody_new_in_doesnt_need_admin_high(string area, string body)
    {
        var (token, _, _) = await SignInTokenAsync(high: false);

        using var response = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("sign-in", """{"title":"x","layout":"wheel"}""", "layout")]
    [InlineData("sign-in", """{"title":"x","rememberMeDays":0}""", "rememberMeDays")]
    [InlineData("sign-in", """{"title":"x","maxLoginAttempts":0}""", "maxLoginAttempts")]
    [InlineData("sign-in", """{"title":"x","lockoutMs":-1}""", "lockoutMs")]
    [InlineData("sign-in", """{"title":"x","resetUrl":"javascript:alert(1)"}""", "resetUrl")]
    [InlineData("sign-in", """{"title":"x","registerUrl":"https://alex:pw@example.com"}""", "registerUrl")]
    [InlineData("sign-in", """{"title":"x","returnHosts":["https://app.example.com"]}""", "returnHosts")]
    [InlineData("sign-in", """{"title":"x","returnHosts":["*"]}""", "returnHosts")]
    [InlineData("sign-in", """{"title":"x","returnHosts":[null]}""", "returnHosts")]
    [InlineData("directory", """{"enabled":true,"mode":"some"}""", "mode")]
    [InlineData("directory", """{"enabled":true,"directoryType":null}""", "directoryType")]
    [InlineData("directory", """{"enabled":true,"hosts":["https://dc.example.com"]}""", "hosts")]
    [InlineData("directory", """{"enabled":true,"hosts":["ldaps://alex:pw@dc.example.com"]}""", "hosts")]
    [InlineData("directory", """{"enabled":true,"bindPasswordSet":true}""", "bindPasswordSet")]
    [InlineData("directory", """{"bindPassword":null}""", "bindPassword")]
    [InlineData("directory-groups", """{"enabled":true,"mappings":{"Staff":4242}}""", null)]
    [InlineData(Sso, """{"autoCreateUsers":false,"groupMappings":{"staff":4242}}""", "groupMappings")]
    [InlineData(Sso, """{"autoCreateUsers":false,"groupMappings":{"staff":4,"STAFF":3}}""", "groupMappings")]
    [InlineData(Sso, """{"autoCreateUsers":false,"defaultGroupId":4242}""", "defaultGroupId")]
    [InlineData(Sso, """{"autoCreateUsers":false,"groupMappingMode":"best"}""", "groupMappingMode")]
    [InlineData(Sso, """{"autoRedirect":true,"autoRedirectProvider":"nobody"}""", "autoRedirectProvider")]
    [InlineData(Generic, """{"enabled":true,"discoveryUrl":"http://id.example.com"}""", "discoveryUrl")]
    [InlineData(Generic, """{"enabled":true,"twoFactor":"some"}""", "twoFactor")]
    [InlineData(Generic, """{"enabled":true,"updateGroupsOnLogin":null}""", "updateGroupsOnLogin")]
    [InlineData(Generic, """{"enabled":true,"recheckHours":-1}""", "recheckHours")]
    [InlineData(Generic, """{"enabled":true,"clientSecretExpires":"soon"}""", "clientSecretExpires")]
    [InlineData(Generic, """{"changesWhoSignsIn":true,"enabled":true,"clientAuth":"certificate"}""", null)]
    [InlineData("recovery", """{"recoveryText":"x","registration":"some"}""", null)]
    [InlineData("recovery", """{"recoveryText":"x","registrationGroupId":1}""", null)]
    [InlineData("recovery", """{"recoveryText":"x","passwordPortalUrl":"http://portal.example.com"}""", null)]
    [InlineData("recovery", """{"recoveryText":"x","registrationPassword":"made-up"}""", "registrationPassword")]
    public async Task One_wrong_sign_in_field_saves_nothing(string area, string body, string? field)
    {
        var (token, _, _) = await SignInTokenAsync(high: true);
        var (_, etag) = await GetAsync(area, token);

        using var refused = await PatchAsync(area, token, body, etag);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        if (field is not null)
        {
            Assert.Equal(field, Assert.Single((await ReadAsync(refused)).GetProperty("errors").EnumerateObject()).Name);
        }

        Assert.Equal(etag, (await GetAsync(area, token)).ETag);
    }

    [Fact]
    public async Task Where_a_provider_points_needs_a_flag_and_its_secret_again()
    {
        var (token, _, _) = await SignInTokenAsync(high: true);

        // A new provider.
        var (_, etag) = await GetAsync(Generic, token);
        using var unasked = await PatchAsync(Generic, token, ProviderSetUp.Replace(",\"changesWhoSignsIn\":true", string.Empty, StringComparison.Ordinal), etag);
        Assert.Contains("Single sign-on", (await AssertRefusedAsync(unasked, HttpStatusCode.Conflict, "signin.changes-who-signs-in")).GetProperty("title").GetString(), StringComparison.Ordinal);
        using var saved = await PatchAsync(Generic, token, ProviderSetUp, etag);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        // Another address, tenant or client.
        etag = saved.Headers.ETag!.ToString();
        foreach (var body in new[] { """{"discoveryUrl":"https://other.example.com/.well-known/openid-configuration"}""", """{"clientId":"other"}""", """{"tenantId":"other"}""" })
        {
            using var moved = await PatchAsync(Generic, token, body, etag);
            await AssertRefusedAsync(moved, HttpStatusCode.Conflict, "signin.changes-who-signs-in");
        }

        // The stored secret never goes to another address.
        const string Move = """{"discoveryUrl":"https://other.example.com/.well-known/openid-configuration","changesWhoSignsIn":true""";
        using var kept = await PatchAsync(Generic, token, Move + "}", etag);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, kept.StatusCode);
        using var sentAgain = await PatchAsync(Generic, token, Move + ""","clientSecret":"another"}""", etag);
        Assert.Equal(HttpStatusCode.OK, sentAgain.StatusCode);
        Assert.Equal("another", await SecretAsync(OidcProviderSettings.SecretName("generic")));

        // Its name isn't about that, and switching single sign-on on with it is.
        using var name = await PatchAsync(Generic, token, """{"name":"Id"}""", sentAgain.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, name.StatusCode);
        var (_, global) = await GetAsync(Sso, token);
        using var on = await PatchAsync(Sso, token, """{"enabled":true}""", global);
        await AssertRefusedAsync(on, HttpStatusCode.Conflict, "signin.changes-who-signs-in");
        using var meant = await PatchAsync(Sso, token, """{"enabled":true,"changesWhoSignsIn":true}""", global);
        Assert.Equal(HttpStatusCode.OK, meant.StatusCode);
    }

    [Theory]
    // Straight to another address, by way of none, and with the placeholder a page shows for a stored secret.
    [InlineData(Generic, """{"discoveryUrl":"https://other.example.com/","changesWhoSignsIn":true}""")]
    [InlineData(Generic, """{"discoveryUrl":"https://other.example.com/","changesWhoSignsIn":true,"clientSecret":"MASK"}""")]
    [InlineData(Generic, """{"discoveryUrl":"","changesWhoSignsIn":true}""", """{"discoveryUrl":"https://other.example.com/","changesWhoSignsIn":true}""")]
    [InlineData("single-sign-on/entra", """{"tenantId":"other","changesWhoSignsIn":true}""")]
    [InlineData("single-sign-on/entra", """{"tenantId":"","changesWhoSignsIn":true}""", """{"tenantId":"other","changesWhoSignsIn":true}""")]
    [InlineData("directory", """{"hosts":["ldaps://other.example.com"]}""")]
    [InlineData("directory", """{"hosts":["ldaps://other.example.com"],"bindPassword":"MASK"}""")]
    [InlineData("directory", """{"hosts":["ldaps://dc.example.com:3269"]}""")]
    [InlineData("directory", """{"hosts":["ldaps://dc.example.com","ldaps://other.example.com"]}""")]
    [InlineData("directory", """{"hosts":[]}""", """{"hosts":["ldaps://other.example.com"]}""")]
    public async Task A_stored_secret_never_goes_along_to_another_address(string area, string first, string? then = null)
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"clientId":"homeport","clientAuth":"secret","discoveryUrl":"https://id.example.com/"}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("entra"), """{"clientId":"homeport","clientAuth":"secret","tenantId":"example"}""");
        await SaveRawAsync(LdapSettings.Section, """{"hosts":["ldaps://dc.example.com"],"useSsl":true,"bindUsername":"lookup"}""");
        string[] names = [OidcProviderSettings.SecretName("generic"), OidcProviderSettings.SecretName("entra"), LdapSettings.BindPasswordSecret];
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            foreach (var name in names)
            {
                await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(name, "made-up", Cancel);
            }
        }

        var (token, _, _) = await SignInTokenAsync(high: true);
        HttpStatusCode last = default;
        foreach (var body in new[] { first, then }.OfType<string>())
        {
            using var response = await PatchAsync(area, token, body.Replace("MASK", SecretStore.Masked, StringComparison.Ordinal), (await GetAsync(area, token)).ETag);
            last = response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, last);
        var saved = await RawAsync(area == "directory" ? LdapSettings.Section : area.Replace("single-sign-on/", "oidc.", StringComparison.Ordinal));
        Assert.DoesNotMatch("other\\.example|:\\s*\"other\"", saved!);
    }

    [Fact]
    public async Task Giving_people_admin_rights_has_to_be_meant()
    {
        var (token, _, _) = await SignInTokenAsync(high: true);

        foreach (var (area, body, who) in new[]
        {
            (Sso, """{"groupMappingMode":"highest_privilege"}""", "\"owners\""),
            // Taking an ordinary mapping away leaves only the Admin one for somebody in both.
            (Sso, """{"groupMappings":{"owners":0}}""", "\"owners\""),
            (Sso, """{"defaultGroupId":1}""", "Co-Admin"),
            (Generic, """{"groupMappings":{"others":0}}""", "\"others\""),
            (Generic, """{"linkAdmins":true}""", "can sign in as them"),
            (Generic, """{"clientId":"other","changesWhoSignsIn":true}""", "\"owners\""),
            ("directory-groups", """{"mappings":{"Staff":0}}""", "\"Staff\""),
            ("directory-groups", """{"defaultGroupId":1}""", "no mapping matches"),
            // The mapping was there already, and counts now.
            ("directory", """{"enabled":true,"changesWhoSignsIn":true}""", "\"Staff\""),
        })
        {
            await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
            await SaveRawAsync(OidcSettings.Section, """{"enabled":true,"groupMappingMode":"lowest_privilege","updateGroupsOnLogin":true,"groupMappings":{"owners":0,"friends":4}}""");
            await SaveRawAsync(LdapSettings.Section, """{"hosts":["ldaps://dc.example.com"],"mode":"both","groups":{"enabled":true,"mappings":{"Staff":1}}}""");
            var (_, etag) = await GetAsync(area, token);
            using var refused = await PatchAsync(area, token, body, etag);
            Assert.Contains(who, (await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "signin.gives-admin-rights")).GetProperty("title").GetString(), StringComparison.Ordinal);
            Assert.Equal(etag, (await GetAsync(area, token)).ETag);
            using var meant = await PatchAsync(area, token, body[..^1] + ""","giveAdminRights":true}""", etag);
            Assert.Equal(HttpStatusCode.OK, meant.StatusCode);
        }
    }

    [Fact]
    public async Task No_token_makes_the_directorys_connection_less_safe()
    {
        var (token, _, _) = await SignInTokenAsync(high: true);
        // A new directory without TLS, or without checking its certificate.
        var (_, none) = await GetAsync("directory", token);
        foreach (var body in new[] { """{"hosts":["dc.example.com"]}""", """{"hosts":["ldaps://dc.example.com"],"useSsl":true,"verifyCertificate":false}""" })
        {
            using var open = await PatchAsync("directory", token, body, none);
            await AssertRefusedAsync(open, HttpStatusCode.Forbidden, "auth.not-for-tokens");
        }

        using var saved = await PatchAsync("directory", token, DirectorySetUp, none);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var etag = saved.Headers.ETag!.ToString();
        foreach (var body in new[]
        {
            """{"verifyCertificate":false,"bindPassword":"made-up","giveAdminRights":true}""",
            """{"useSsl":false,"hosts":["ldap://dc.example.com"],"bindPassword":"made-up","changesWhoSignsIn":true,"giveAdminRights":true}""",
        })
        {
            using var weaker = await PatchAsync("directory", token, body, etag);
            await AssertRefusedAsync(weaker, HttpStatusCode.Forbidden, "auth.not-for-tokens");
        }

        // Another server: the stored password stays with the old one, so it's sent again in the same change.
        using var kept = await PatchAsync("directory", token, """{"hosts":["ldaps://other.example.com"],"changesWhoSignsIn":true,"giveAdminRights":true}""", etag);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, kept.StatusCode);
        using var moved = await PatchAsync("directory", token, """{"hosts":["ldaps://other.example.com"],"bindPassword":"another","changesWhoSignsIn":true,"giveAdminRights":true}""", etag);
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal("another", await SecretAsync(LdapSettings.BindPasswordSecret));

        // One a person saved without TLS doesn't start to check passwords because of a token.
        await SaveRawAsync(LdapSettings.Section, """{"hosts":["dc.example.com"],"mode":"both"}""");
        using var on = await PatchAsync("directory", token, """{"enabled":true,"changesWhoSignsIn":true}""", (await GetAsync("directory", token)).ETag);
        await AssertRefusedAsync(on, HttpStatusCode.Forbidden, "auth.not-for-tokens");
    }

    [Theory]
    [InlineData("""{"clientSecretFile":"file:/run/secrets/other"}""")]
    [InlineData("""{"trustProviderTwoFactor":false}""")]
    [InlineData("""{"twoFactorAcr":"mfa"}""")]
    [InlineData("""{"discoveryUrl":"https://other.example.com","changesWhoSignsIn":true}""")]
    public async Task Some_of_a_provider_is_only_for_a_person(string body)
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"),
            """{"clientId":"homeport","discoveryUrl":"https://id.example.com","clientSecretFile":"file:/run/secrets/one"}""");
        var (token, _, _) = await SignInTokenAsync(high: true);

        using var refused = await PatchAsync(Generic, token, body, (await GetAsync(Generic, token)).ETag);

        await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, "auth.not-for-tokens");
    }

    [Fact]
    public async Task Another_directory_has_to_be_meant_twice()
    {
        await SaveRawAsync(LdapSettings.Section, """{"enabled":true,"mode":"both","hosts":["ldaps://dc.example.com"],"useSsl":true,"baseDn":"dc=example,dc=com"}""");
        var (token, _, _) = await SignInTokenAsync(high: true);
        var (_, etag) = await GetAsync("directory", token);

        foreach (var body in new[]
        {
            """{"hosts":["ldaps://other.example.com"]}""", """{"hosts":["ldaps://dc.example.com:3269"]}""", """{"hosts":["ldaps://dc.example.com","ldaps://other.example.com"]}""",
            """{"baseDn":"ou=other,dc=example,dc=com"}""", """{"userPrefix":"OTHER\\"}""", """{"userSuffix":"@other.example.com"}""",
        })
        {
            using var unasked = await PatchAsync("directory", token, body, etag);
            await AssertRefusedAsync(unasked, HttpStatusCode.Conflict, "signin.changes-who-signs-in");
            using var half = await PatchAsync("directory", token, body[..^1] + ""","changesWhoSignsIn":true}""", etag);
            Assert.Contains("Admins and Co-Admins", (await AssertRefusedAsync(half, HttpStatusCode.Conflict, "signin.gives-admin-rights")).GetProperty("title").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(etag, (await GetAsync("directory", token)).ETag);
        foreach (var body in new[] { """{"bindUsername":"lookup"}""", """{"bindPassword":"made-up"}""", """{"directoryType":"openLdap"}""", """{"useStartTls":true}""" })
        {
            using var unasked = await PatchAsync("directory", token, body, etag);
            await AssertRefusedAsync(unasked, HttpStatusCode.Conflict, "signin.gives-admin-rights");
        }

        using var other = await PatchAsync("directory", token, """{"bindUsername":"lookup","giveAdminRights":true}""", etag);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        using var meant = await PatchAsync("directory", token, """{"baseDn":"ou=other,dc=example,dc=com","changesWhoSignsIn":true,"giveAdminRights":true}""", other.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, meant.StatusCode);
    }

    [Fact]
    public async Task The_page_asks_the_same_about_another_directory()
    {
        await SaveRawAsync(LdapSettings.Section, """{"enabled":true,"mode":"both","hosts":["ldaps://dc.example.com"],"useSsl":true,"groups":{"enabled":true,"mappings":{"Bosses":0}}}""");
        var scopes = _factory.Services.GetRequiredService<IServiceScopeFactory>();
        // The page's form may hold an older mapping: the stored one counts.
        LdapSettings Form(string host) => new() { Enabled = true, Mode = LdapSettings.Both, Hosts = [host], UseSsl = true };

        Assert.Null(await SigninSettingsAdmin.QuestionAsync(scopes, Form("ldaps://dc.example.com"), null, Cancel));
        var question = await SigninSettingsAdmin.QuestionAsync(scopes, Form("ldaps://other.example.com"), null, Cancel);
        Assert.Contains("decides whose password counts, for Admins and Co-Admins", question, StringComparison.Ordinal);
        Assert.Contains("\"Bosses\" becomes an Admin", question, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_setting_of_the_directory_asks_while_it_can_give_admin_rights()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        static LdapSettings Saved(string mode) => new()
        {
            Enabled = true, Mode = mode, Hosts = ["ldaps://dc.example.com"], BaseDn = "dc=example,dc=com",
            Groups = new() { Enabled = true, NestedGroups = true, Mappings = new() { ["Owners"] = GroupLevels.Admin } },
        };
        Task<string?> AskAsync(LdapSettings before, LdapSettings after, string? password = null) =>
            SigninSettingsAdmin.QuestionAsync(scope.ServiceProvider, before, after, password, Cancel);

        // Also while it only reads groups (internal). The mapping and the attributes have pages of their own.
        foreach (var mode in new[] { LdapSettings.Both, LdapSettings.Internal })
        {
            string[] elsewhere = [nameof(LdapSettings.Attributes), nameof(LdapSettings.Groups), nameof(LdapSettings.Other)];
            foreach (var property in typeof(LdapSettings).GetProperties().Where(p => p.CanWrite && !elsewhere.Contains(p.Name)))
            {
                var changed = Saved(mode);
                property.SetValue(changed, property.GetValue(changed) switch
                {
                    bool on => !on,
                    List<string> => new List<string> { "ldaps://other.example.com" },
                    string when property.Name == nameof(LdapSettings.Mode) => LdapSettings.External,
                    string => "other",
                    var value => throw new InvalidOperationException($"{property.Name} is new, a {value?.GetType()}: change it here too."),
                });

                // Only switching the directory off gives nobody anything; switching it on asks.
                var off = property.Name == nameof(LdapSettings.Enabled);
                Assert.True((off ? await AskAsync(changed, Saved(mode)) : await AskAsync(Saved(mode), changed)) is not null, $"{property.Name} doesn't ask ({mode}).");
            }

            Assert.Contains("\"Owners\"", await AskAsync(Saved(mode), Saved(mode), "made-up"), StringComparison.Ordinal);
            Assert.Null(await AskAsync(Saved(mode), Saved(mode)));
            Assert.Null(await AskAsync(Saved(mode), Saved(mode), SecretStore.Masked));
        }

        var nobody = Saved(LdapSettings.Internal);
        nobody.Groups.Mappings = new() { ["Friends"] = GroupLevels.User };
        Assert.Null(await AskAsync(nobody, new() { Enabled = true, Hosts = ["ldaps://other.example.com"] }));
    }

    [Fact]
    public async Task A_directory_that_starts_to_check_passwords_asks_about_the_admins_in_it()
    {
        await SaveRawAsync(LdapSettings.Section, """{"mode":"both","hosts":["ldaps://dc.example.com"],"useSsl":true}""");
        var admin = await _factory.AddUserAsync("directory-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == admin.Id, Cancel)).AuthSource = DirectoryIdentity.Provider;
            await db.SaveChangesAsync(Cancel);
        });
        var (token, _, _) = await SignInTokenAsync(high: true);

        using var refused = await PatchAsync("directory", token, """{"enabled":true,"changesWhoSignsIn":true}""", (await GetAsync("directory", token)).ETag);

        await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "signin.gives-admin-rights");
    }

    [Theory]
    [InlineData("""{"mappings":{"Bosses":4}}""")]
    [InlineData("""{"mappings":{"Bosses":1}}""")]
    [InlineData("""{"mappings":{"Staff":4}}""")]
    [InlineData("""{"mappings":{"Bosses":0},"denyWhenNoMatch":true}""")]
    [InlineData("""{"mappings":{"nobody":4},"denyWhenNoMatch":true}""")]
    [InlineData("""{"mappings":{"Bosses":0}}""", true)]
    public async Task Taking_directory_admins_their_rights_needs_admin_high(string body, bool deny = false)
    {
        await SaveRawAsync(LdapSettings.Section,
            $$$"""{"hosts":["ldaps://dc.example.com"],"groups":{"enabled":true,"defaultGroupId":4,"denyWhenNoMatch":{{{(deny ? "true" : "false")}}},"mappings":{"Bosses":0,"Staff":4} } }""");
        var (low, _, _) = await SignInTokenAsync(high: false);
        var (_, etag) = await GetAsync("directory-groups", low);

        using var refused = await PatchAsync("directory-groups", low, body, etag);
        await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, "auth.high-risk");
        Assert.Equal(etag, (await GetAsync("directory-groups", low)).ETag);

        using var allowed = await PatchAsync("directory-groups", (await SignInTokenAsync(high: true)).Token, body[..^1] + ""","giveAdminRights":true}""", etag);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [InlineData(false, HttpStatusCode.OK)]
    public async Task An_ordinary_mapping_needs_admin_high_once_a_directory_account_is_an_admin(bool any, HttpStatusCode expected)
    {
        await SaveRawAsync(LdapSettings.Section, """{"hosts":["ldaps://dc.example.com"],"groups":{"enabled":true}}""");
        var user = await _factory.AddUserAsync("made-admin-by-hand", GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == user.Id, Cancel)).AuthSource = any ? DirectoryIdentity.Provider : "local";
            await db.SaveChangesAsync(Cancel);
        });
        var (token, _, _) = await SignInTokenAsync(high: false);

        using var response = await PatchAsync("directory-groups", token, """{"mappings":{"Everyone":4}}""", (await GetAsync("directory-groups", token)).ETag);

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("""{"discoveryUrl":"https://other.example.net/"}""")]
    [InlineData("""{"clientId":"other"}""")]
    [InlineData("""{"tenantId":"other"}""")]
    public async Task What_was_trusted_at_the_old_address_doesnt_move_along(string body)
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """
            {"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com","trustProviderTwoFactor":true,"twoFactorAcr":"gold","linkAdmins":true,"trustUsernames":true,"pinnedKeys":["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"]}
            """);
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        var (token, _, _) = await SignInTokenAsync(high: true);
        var (_, etag) = await GetAsync(Generic, token);
        Assert.Null(await ConnectionChangedAsync());

        // Asking for it to stay on, or for the second step, doesn't help a token.
        using var moved = await PatchAsync(Generic, token, body[..^1] + ""","linkAdmins":true,"trustProviderTwoFactor":true,"changesWhoSignsIn":true}""", etag);

        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        var (view, _) = await GetAsync(Generic, token);
        Assert.False(view.GetProperty("trustProviderTwoFactor").GetBoolean());
        Assert.False(view.GetProperty("linkAdmins").GetBoolean());
        Assert.False(view.GetProperty("trustUsernames").GetBoolean());
        Assert.Equal(string.Empty, view.GetProperty("twoFactorAcr").GetString());
        Assert.Equal(1, view.GetProperty("pinnedKeys").GetArrayLength());
        Assert.Contains("trustProviderTwoFactor", Assert.Single(await _factory.AuditAsync(SignInChanges.ByTokenAction)).Detail, StringComparison.Ordinal);
        Assert.EndsWith("; switched off with it: linking Admin and Co-Admin accounts automatically, linking people by their user name and the acr value that means multi-factor",
            Assert.Single(await _factory.AuditAsync(OidcAdminActions.ProviderAction)).Detail, StringComparison.Ordinal);

        // Sessions from before it are never named to the new one. Nobody reads or sets that time here.
        var changed = Assert.NotNull(await ConnectionChangedAsync());
        Assert.Equal(DateTime.UtcNow, changed, TimeSpan.FromMinutes(1));
        Assert.False(view.TryGetProperty(OidcConnection.Property, out _));
        using var set = await PatchAsync(Generic, token, """{"connectionChanged":"2020-01-01T00:00:00Z"}""", (await GetAsync(Generic, token)).ETag);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, set.StatusCode);
        using var named = await PatchAsync(Generic, token, """{"name":"Id"}""", (await GetAsync(Generic, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, named.StatusCode);
        Assert.Equal(changed, await ConnectionChangedAsync());

        async Task<DateTime?> ConnectionChangedAsync()
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("generic"), TestContext.Current.CancellationToken)).ConnectionChanged;
        }
    }

    [Theory]
    [InlineData("ship", "signOutAtProvider")]
    [InlineData("ship", "backChannelLogout")]
    [InlineData("generic", "signOutAtProvider")]
    [InlineData("generic", "backChannelLogout")]
    public async Task Signing_out_at_SHIP_is_on_until_somebody_sets_it(string provider, string field)
    {
        // Another provider that points at SHIP is SHIP too, by its name here.
        await SaveRawAsync(OidcProviderSettings.SectionFor(provider),
            """{"enabled":true,"name":"SHIP","clientId":"homeport","discoveryUrl":"https://ship.example.com/.well-known/openid-configuration"}""");
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        var area = "single-sign-on/" + provider;
        var (token, _, _) = await SignInTokenAsync(high: true);
        var (before, untouched) = await GetAsync(area, token);
        Assert.True(before.GetProperty("signOutAtProvider").GetBoolean());
        Assert.True(before.GetProperty("backChannelLogout").GetBoolean());

        // Another setting doesn't choose it.
        using var other = await PatchAsync(area, token, """{"recheckHours":5}""", untouched);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal((false, false, false, false), await SignOutAsync());

        // The value it has already is a choice as well, so it stays when this isn't SHIP any more.
        using var same = await PatchAsync(area, token, $$"""{"{{field}}":true}""", (await GetAsync(area, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        var signOut = field == "signOutAtProvider";
        Assert.Equal((signOut, signOut, !signOut, !signOut), await SignOutAsync());
        Assert.EndsWith($": {area} {field}", WeakerField.WithoutMarks((await _factory.AuditAsync(SignInChanges.ByTokenAction)).OrderBy(entry => entry.Id).Last().Detail!), StringComparison.Ordinal);

        using var off = await PatchAsync(area, token, $$"""{"{{field}}":false}""", (await GetAsync(area, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.False((await ReadAsync(off)).GetProperty(field).GetBoolean());
        var (after, _) = await GetAsync(area, token);
        Assert.False(after.GetProperty(field).GetBoolean());
        Assert.True(after.GetProperty(signOut ? "backChannelLogout" : "signOutAtProvider").GetBoolean());
        var saved = await SavedAsync();
        Assert.Equal((!signOut, signOut), (saved.SignsOutAtProvider(isShip: true), saved.AcceptsBackChannelLogout(isShip: true)));

        async Task<(bool, bool, bool, bool)> SignOutAsync()
        {
            var now = await SavedAsync();
            return (now.SignOutAtProvider, now.SignOutChosen, now.BackChannelLogout, now.BackChannelChosen);
        }

        Task<OidcProviderSettings> SavedAsync() => _factory.QueryAsync(db =>
            new SettingsStore(db, TimeProvider.System).GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(provider), Cancel));
    }

    [Fact]
    public async Task Off_before_it_was_SHIP_stays_off_once_somebody_said_so()
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"name":"Id","clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        var (token, _, _) = await SignInTokenAsync(high: true);

        using var said = await PatchAsync(Generic, token, """{"signOutAtProvider":false}""", (await GetAsync(Generic, token)).ETag);
        using var named = await PatchAsync(Generic, token, """{"name":"SHIP"}""", (await GetAsync(Generic, token)).ETag);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (said.StatusCode, named.StatusCode));
        var (view, _) = await GetAsync(Generic, token);
        Assert.False(view.GetProperty("signOutAtProvider").GetBoolean());
        Assert.True(view.GetProperty("backChannelLogout").GetBoolean());
    }

    [Fact]
    public async Task An_empty_pinned_key_is_no_pinned_key_and_takes_a_person()
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """
            {"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com","groupMappings":{"owners":1},"pinnedKeys":["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"]}
            """);
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        var (token, _, _) = await SignInTokenAsync(high: true);

        using var person = await PersonAsync();
        foreach (var none in new[] { "[]", """[""]""", """[" "]""" })
        {
            using var refused = await PatchAsync(Generic, token, $$"""{"pinnedKeys":{{none}}}""", (await GetAsync(Generic, token)).ETag);
            await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, "auth.not-for-tokens");
            Assert.Equal("signin.gives-admin-rights", (await SendAsPersonAsync(person, Generic, $$"""{"pinnedKeys":{{none}}}""")).Code);
        }
    }

    [Fact]
    public async Task A_token_never_brings_a_providers_second_step_along()
    {
        // On for a provider nobody set up, and for one a person switched off.
        var (token, _, _) = await SignInTokenAsync(high: true);
        using var fresh = await PatchAsync(Generic, token, ProviderSetUp, (await GetAsync(Generic, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.False((await GetAsync(Generic, token)).View.GetProperty("trustProviderTwoFactor").GetBoolean());

        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"clientId":"homeport","discoveryUrl":"https://id.example.com","trustProviderTwoFactor":true}""");
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        using var on = await PatchAsync(Generic, token, """{"enabled":true,"changesWhoSignsIn":true}""", (await GetAsync(Generic, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.False((await GetAsync(Generic, token)).View.GetProperty("trustProviderTwoFactor").GetBoolean());
    }

    [Fact]
    public async Task Turning_single_sign_on_on_doesnt_let_a_token_bring_second_steps_along()
    {
        const string Trusted = """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com","trustProviderTwoFactor":true}""";
        await SaveRawAsync(OidcSettings.Section, """{"enabled":false}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), Trusted);
        await SaveRawAsync(OidcProviderSettings.SectionFor("keycloak"), Trusted.Replace("\"enabled\":true", "\"enabled\":false", StringComparison.Ordinal));
        var (token, _, _) = await SignInTokenAsync(high: true);

        using var on = await PatchAsync(Sso, token, """{"enabled":true,"changesWhoSignsIn":true}""", (await GetAsync(Sso, token)).ETag);

        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.False((await GetAsync(Generic, token)).View.GetProperty("trustProviderTwoFactor").GetBoolean());
        // One that's off gets there when it's turned on.
        Assert.True((await GetAsync("single-sign-on/keycloak", token)).View.GetProperty("trustProviderTwoFactor").GetBoolean());
        Assert.StartsWith("generic: its second step doesn't count", Assert.Single(await _factory.AuditAsync(OidcAdminActions.ProviderAction)).Detail, StringComparison.Ordinal);

        // It was on already, and a person had turned the second step on again.
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), Trusted);
        using var again = await PatchAsync(Sso, token, """{"enabled":true,"autoCreateUsers":false}""", (await GetAsync(Sso, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.True((await GetAsync(Generic, token)).View.GetProperty("trustProviderTwoFactor").GetBoolean());
    }

    [Fact]
    public async Task Two_spellings_of_a_group_keep_their_order()
    {
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true,"groupMappings":{"owners":4,"OWNERS":0,"staff":4}}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
        var (low, _, _) = await SignInTokenAsync(high: false);
        var (high, _, _) = await SignInTokenAsync(high: true);
        var (_, etag) = await GetAsync(Sso, low);

        foreach (var token in new[] { low, high })
        {
            using var turned = await PatchAsync(Sso, token, """{"groupMappings":{"OWNERS":0,"owners":4,"staff":4},"giveAdminRights":true}""", etag);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, turned.StatusCode);
        }

        // Leaving out the one that counted makes the other count.
        const string One = """{"groupMappings":{"OWNERS":0,"staff":4},"giveAdminRights":true}""";
        using var refused = await PatchAsync(Sso, low, One, etag);
        await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, "auth.high-risk");
        using var others = await PatchAsync(Sso, high, """{"groupMappings":{"staff":4,"owners":4,"OWNERS":0}}""", etag);
        Assert.Equal(HttpStatusCode.OK, others.StatusCode);
        using var allowed = await PatchAsync(Sso, high, One, (await GetAsync(Sso, high)).ETag);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Somebody_in_two_directory_groups_doesnt_lose_admin_rights_unnoticed()
    {
        // No group for everyone else: whoever no mapping matches keeps theirs.
        await SaveRawAsync(LdapSettings.Section, """{"hosts":["ldaps://dc.example.com"],"groups":{"enabled":true,"mappings":{"Bosses":0,"Staff":4}}}""");
        var (low, _, _) = await SignInTokenAsync(high: false);

        using var refused = await PatchAsync("directory-groups", low, """{"mappings":{"Staff":4}}""", (await GetAsync("directory-groups", low)).ETag);

        await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, "auth.high-risk");
    }

    [Fact]
    public async Task A_provider_the_sign_in_page_goes_straight_to_stays_usable()
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true,"autoRedirect":true,"autoRedirectProvider":"generic"}""");
        var (token, _, _) = await SignInTokenAsync(high: true);

        foreach (var (area, body) in new[]
        {
            (Generic, """{"enabled":false}"""), (Generic, """{"clientId":"","changesWhoSignsIn":true}"""), (Generic, """{"discoveryUrl":"","changesWhoSignsIn":true}"""),
            (Sso, """{"autoRedirectProvider":"google"}"""),
        })
        {
            using var refused = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
            Assert.Contains("goes straight to", (await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "signin.redirect-depends")).GetProperty("title").GetString(), StringComparison.Ordinal);
        }

        using var first = await PatchAsync(Sso, token, """{"autoRedirect":false}""", (await GetAsync(Sso, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var then = await PatchAsync(Generic, token, """{"enabled":false}""", (await GetAsync(Generic, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, then.StatusCode);
    }

    [Theory]
    [InlineData(Generic, "signin.redirect-depends")]
    [InlineData("single-sign-on/ship", "signin.ship-depends")]
    public async Task A_provider_people_are_sent_to_keeps_what_it_proves_itself_with(string area, string code)
    {
        var id = area[(area.LastIndexOf('/') + 1)..];
        await SaveProviderAsync("secret");
        await SaveRawAsync(OidcSettings.Section, area == Generic ? """{"enabled":true,"autoRedirect":true,"autoRedirectProvider":"generic"}""" : """{"enabled":true}""");
        if (area != Generic)
        {
            await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(
                ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = "https://id.example.com" }, Cancel));
        }

        var (token, _, _) = await SignInTokenAsync(high: true);

        // Whether an Admin said it needs a secret or nobody did, it had one and sign-in used it.
        foreach (var auth in new[] { "secret", "" })
        {
            await SaveProviderAsync(auth);
            await SetSecretAsync("synthetic-client");
            Assert.Equal((HttpStatusCode.Conflict, code), await SendAsync("""{"clientSecret":""}"""));
            Assert.Equal("synthetic-client", await SecretAsync());
            Assert.Equal(HttpStatusCode.OK, (await SendAsync("""{"clientSecret":"synthetic-other"}""")).Status);
        }

        // One that needs none, and one that never had any as far as HomePort knows.
        await SaveProviderAsync("none");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("""{"clientSecret":""}""")).Status);
        await SaveProviderAsync("");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("""{"name":"Work"}""")).Status);

        // One in a file doesn't need the stored one.
        Directory.CreateDirectory(_factory.SecretFilesPath);
        var file = Path.Combine(_factory.SecretFilesPath, id + "-secret");
        await File.WriteAllTextAsync(file, "synthetic-file", Cancel);
        await SaveProviderAsync("secret", "file:" + file.Replace('\\', '/'));
        await SetSecretAsync("synthetic-client");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("""{"clientSecret":""}""")).Status);
        Assert.Null(await SecretAsync());

        Task SaveProviderAsync(string auth, string file = "") => SaveRawAsync(OidcProviderSettings.SectionFor(id),
            $$"""{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com/.well-known/openid-configuration","clientAuth":"{{auth}}","clientSecretFile":"{{file}}"}""");

        async Task<(HttpStatusCode Status, string? Code)> SendAsync(string body)
        {
            using var response = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
            return (response.StatusCode, response.IsSuccessStatusCode ? null : (await ReadAsync(response)).GetProperty("code").GetString());
        }

        async Task SetSecretAsync(string value)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName(id), value, Cancel);
        }

        async Task<string?> SecretAsync()
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(OidcProviderSettings.SecretName(id), Cancel);
        }
    }

    [Fact]
    public async Task With_only_single_sign_on_the_last_provider_that_works_stays()
    {
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com","clientAuth":"secret"}""");
        var (token, _, _) = await SignInTokenAsync(high: true);

        // No secret yet.
        using var early = await PatchAsync("sign-in", token, """{"layout":"sso_only"}""", (await GetAsync("sign-in", token)).ETag);
        await AssertRefusedAsync(early, HttpStatusCode.Conflict, "signin.only-sso-depends");

        foreach (var (area, body) in new[] { (Generic, """{"clientSecret":"synthetic"}"""), ("sign-in", """{"layout":"sso_only"}""") })
        {
            using var saved = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        using var gone = await PatchAsync(Generic, token, """{"clientSecret":""}""", (await GetAsync(Generic, token)).ETag);
        await AssertRefusedAsync(gone, HttpStatusCode.Conflict, "signin.only-sso-depends");
        Assert.True((await GetAsync(Generic, token)).View.GetProperty("clientSecretSet").GetBoolean());

        // With the form back, it may go.
        foreach (var (area, body) in new[] { ("sign-in", """{"layout":"sso_first"}"""), (Generic, """{"clientSecret":""}""") })
        {
            using var saved = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }
    }

    [Theory]
    [InlineData("sign-in", """{"layout":"sso_only"}""", "signin.only-sso-depends")]
    [InlineData(Sso, """{"autoRedirect":true}""", "signin.redirect-depends")]
    public async Task Nobody_is_sent_to_a_provider_whose_secret_file_cannot_be_read(string area, string body, string code)
    {
        Directory.CreateDirectory(_factory.SecretFilesPath);
        var file = Path.Combine(_factory.SecretFilesPath, Guid.NewGuid().ToString("N"));
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true,"autoRedirectProvider":"generic"}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"),
            $$"""{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com","clientAuth":"secret","clientSecretFile":"file:{{file.Replace('\\', '/')}}"}""");
        var (token, _, _) = await SignInTokenAsync(high: true);

        using var refused = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
        await AssertRefusedAsync(refused, HttpStatusCode.Conflict, code);

        await File.WriteAllTextAsync(file, "synthetic-file", Cancel);
        using var saved = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
    }

    [Theory]
    [InlineData("sign-in", """{"layout":"sso_only"}""")]
    [InlineData(Sso, """{"autoRedirect":true}""")]
    public async Task Only_a_token_that_may_read_hears_what_a_provider_is_called_here(string area, string body)
    {
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true,"autoRedirectProvider":"generic"}""");
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"name":"Private name","clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
        // One that works, so switching it off leaves the other, which HomePort can't tell about.
        await SaveRawAsync(OidcProviderSettings.SectionFor("keycloak"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://id.example.com","clientAuth":"none"}""");
        if (area == "sign-in")
        {
            await SaveRawAsync(SigninSettings.Section, body);
            (area, body) = ("single-sign-on/keycloak", """{"enabled":false}""");
        }
        else
        {
            await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":false,"name":"Private name","clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
        }

        var (reader, _, _) = await SignInTokenAsync(high: true);
        var (writer, _, _) = await SignInTokenAsync(high: true, AgentScopes.SigninWrite);
        var etag = (await GetAsync(area, reader)).ETag;
        foreach (var (token, name) in new[] { (reader, "Private name"), (writer, "Other OpenID Connect") })
        {
            using var refused = await PatchAsync(area, token, body, etag);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var text = await refused.Content.ReadAsStringAsync(Cancel);
            Assert.Contains(name, text, StringComparison.Ordinal);
            Assert.Equal(token == reader, text.Contains("Private name", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task The_SHIP_HomePort_follows_stays_a_way_in()
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("ship"), """{"enabled":true,"clientId":"homeport","discoveryUrl":"https://ship.example.com/.well-known/openid-configuration"}""");
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true}""");
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = "https://ship.example.com" }, Cancel);
        });
        var (token, _, _) = await SignInTokenAsync(high: true);

        foreach (var (area, body) in new[]
        {
            (Sso, """{"enabled":false}"""), ("single-sign-on/ship", """{"enabled":false}"""),
            ("single-sign-on/ship", """{"discoveryUrl":"https://other.example.com/.well-known/openid-configuration","changesWhoSignsIn":true}"""),
        })
        {
            using var refused = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "signin.ship-depends");
        }
    }

    [Fact]
    public async Task The_last_admins_way_in_stays()
    {
        // The token's Admin signs in with a HomePort password only, which "external" ends.
        var (token, _, owner) = await SignInTokenAsync(high: true);
        await _factory.UpdateAsync(async db =>
        {
            var saved = await db.Users.SingleAsync(u => u.Id == owner.Id, Cancel);
            saved.PasswordHash = LocalPasswords.Hash(saved, "correct horse battery");
            await db.SaveChangesAsync(Cancel);
        });

        using var refused = await PatchAsync("directory", token, DirectorySetUp.Replace("\"both\"", "\"external\"", StringComparison.Ordinal), (await GetAsync("directory", token)).ETag);

        await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "signin.no-admin-left");
    }

    [Theory]
    [InlineData("second step", HttpStatusCode.Forbidden)]
    [InlineData("group", HttpStatusCode.Unauthorized)]
    [InlineData("disabled", HttpStatusCode.Unauthorized)]
    [InlineData("locked", HttpStatusCode.Unauthorized)]
    public async Task Writing_ends_with_the_next_request_when_its_admin_changes(string what, HttpStatusCode status)
    {
        var (token, _, owner) = await SignInTokenAsync(high: true);
        var (_, etag) = await GetAsync("sign-in", token);
        await _factory.UpdateAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == owner.Id, Cancel);
            (user.GroupId, user.Disabled, user.Locked) = (what == "group" ? GroupLevels.CoAdmin : user.GroupId, what == "disabled", what == "locked");
            db.Secrets.RemoveRange(db.Secrets.Where(s => what == "second step" && s.Name == PasswordSignIn.TotpSecretName(owner.Id)));
            await db.SaveChangesAsync(Cancel);
        });

        using var refused = await PatchAsync("sign-in", token, """{"title":"Hello"}""", etag);

        Assert.Equal(status, refused.StatusCode);
        if (status == HttpStatusCode.Forbidden)
        {
            Assert.Equal("auth.owner-second-step", (await ReadAsync(refused)).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Every_change_by_a_token_alerts_the_admins_whatever_is_switched_off()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var raised = new List<SecurityAlert>();
        var scan = new ScanContext(scope.ServiceProvider.GetRequiredService<HomePortDb>(), new SecurityAlertSettings(), new FailedSignInCounter(), raised.Add, new SecurityAlertState());
        foreach (var token in new[] { "api:7", "api:8" })
        {
            await AuditAlerts.ClassifyAsync(scan, new AuditEntry { Action = SignInChanges.ByTokenAction, Detail = "API token 7 'made-up name': sign-in title", Username = "alex", Via = token, Time = DateTime.UtcNow }, Cancel);
        }

        Assert.Equal(2, raised.Select(alert => alert.ThrottleKey).Distinct().Count());
        Assert.All(raised, alert =>
        {
            Assert.True(alert.Always);
            Assert.Contains("alex", alert.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("made-up", alert.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task One_tokens_repeated_changes_share_one_alert_and_hold_nothing_else_up()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var throttle = new SecurityAlertThrottle();
        var now = DateTime.UtcNow;
        var sent = new List<SecurityAlert>();
        var scan = new ScanContext(scope.ServiceProvider.GetRequiredService<HomePortDb>(), new SecurityAlertSettings(), new FailedSignInCounter(), alert =>
        {
            var passed = throttle.TryPass(alert, now, out var extra);
            sent.AddRange(extra);
            if (passed)
            {
                sent.Add(alert);
            }
        }, new SecurityAlertState());
        // Ids no entry has: each is its own change.
        var id = 9_000_000_000;
        async Task<List<SecurityAlert>> ChangeAsync(string? via, string action, string detail)
        {
            sent.Clear();
            await AuditAlerts.ClassifyAsync(scan, new AuditEntry { Id = id++, Action = action, Detail = detail, Username = "alex", Via = via, Time = now }, Cancel);
            return [.. sent];
        }

        Task<List<SecurityAlert>> FieldAsync(string via, string field) => ChangeAsync(via, SignInChanges.ByTokenAction, $"API token 7 'made-up name': {field}");

        Assert.Single(await FieldAsync("api:9007", "sign-in maxLoginAttempts"));
        for (var i = 0; i < 200; i++)
        {
            Assert.Empty(await FieldAsync("api:9007", "sign-in maxLoginAttempts"));
        }

        // Another kind by the same token, another token, its harmless ones, and people aren't held up.
        Assert.Contains("directory baseDn", Assert.Single(await FieldAsync("api:9007", "directory baseDn")).Text, StringComparison.Ordinal);
        Assert.Empty(await FieldAsync("api:9007", "directory baseDn, sign-in maxLoginAttempts"));
        Assert.Single(await FieldAsync("api:9008", "sign-in maxLoginAttempts"));
        Assert.Single(await FieldAsync("api:9007", "sign-in title"));
        Assert.Single(await ChangeAsync(null, OidcAdminActions.ProviderAction, "generic settings saved"));
        Assert.Single(await ChangeAsync(null, OidcAdminActions.ProviderAction, "generic settings saved"));

        // Switching an app's alerts off and on again and again: one each for the two apps.
        Assert.Single(await ChangeAsync("api:9007", SecurityAlertsAdmin.SourceOffAction, "Switched off ship alerts"));
        Assert.Single(await ChangeAsync("api:9007", SecurityAlertsAdmin.SourceOffAction, "Switched off rigging alerts"));
        Assert.Empty(await ChangeAsync("api:9007", SecurityAlertsAdmin.SourceOffAction, "Switched off ship alerts"));
        Assert.Single(await ChangeAsync(null, SecurityAlertsAdmin.SourceOffAction, "Switched off ship alerts"));
        Assert.Single(await ChangeAsync(null, SecurityAlertsAdmin.SourceOffAction, "Switched off ship alerts"));

        var later = now + SecurityAlertThrottle.Window;
        var summary = Assert.Single(throttle.Due(later, later), alert => alert.ThrottleKey == "signin-by-token:change:api:9007");
        Assert.Equal(201, summary.Count);
        Assert.True(summary.Always);
        Assert.Contains("sign-in maxLoginAttempts, directory baseDn", summary.Text, StringComparison.Ordinal);
        now = later;
        Assert.Single(await FieldAsync("api:9007", "sign-in maxLoginAttempts"));
    }

    private static readonly string[] NotOrdinary = ["sign-in maxLoginAttempts (weaker: up to 50)", "directory hosts (#aaaaaaaaaaaa was #bbbbbbbbbbbb)", "sign-in matchUserIp (weaker #aaaaaaaaaaaa was #bbbbbbbbbbbb)"];

    [Fact]
    public async Task A_token_that_keeps_changing_something_new_gets_seven_alerts_and_what_weakens_still_alerts()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var throttle = new SecurityAlertThrottle();
        var now = DateTime.UtcNow;
        var sent = new List<SecurityAlert>();
        var scan = new ScanContext(scope.ServiceProvider.GetRequiredService<HomePortDb>(), new SecurityAlertSettings(), new FailedSignInCounter(), alert =>
        {
            var passed = throttle.TryPass(alert, now, out var extra);
            sent.AddRange(extra);
            if (passed)
            {
                sent.Add(alert);
            }
        }, new SecurityAlertState());

        // Resetting passwords over and over, one alert for each account, takes none of the places.
        for (var i = 0; i < 90; i++)
        {
            scan.State.Admins[9_000_000 + (i % 30)] = GroupLevels.Admin;
            await AuditAlerts.ClassifyAsync(scan, new AuditEntry { Id = 9_100_001_000 + i, Action = "user.password-reset", Detail = $"User {9_000_000 + (i % 30)} 'admin{i % 30}'", UserId = 1, Username = "alex", Via = "api:9009", Time = now }, Cancel);
        }

        Assert.Equal(30, sent.Count);
        sent.Clear();

        for (var i = 1; i <= 30; i++)
        {
            await AuditAlerts.ClassifyAsync(scan, new AuditEntry { Id = 9_100_000_000 + i, Action = SignInChanges.ByTokenAction, Detail = $"API token 7 'x': directory field{i}", Username = "alex", Via = "api:9009", Time = now }, Cancel);
        }

        Assert.Equal(SecurityAlertThrottle.OrdinaryPlaces, sent.Count);
        Assert.Contains("directory field7.", sent[^1].Text, StringComparison.Ordinal);
        Assert.Equal(sent[^1], Assert.Single(sent, alert => alert.Text.Contains("More ordinary changes like these wait for one summary now.", StringComparison.Ordinal)));

        // After all those ordinary ones each of these still goes out at once.
        foreach (var (i, field) in NotOrdinary.Index())
        {
            await AuditAlerts.ClassifyAsync(scan, new AuditEntry { Id = 9_100_000_100 + i, Action = SignInChanges.ByTokenAction, Detail = $"API token 7 'x': {field} (in use: directory)", Username = "alex", Via = "api:9009", Time = now }, Cancel);
            Assert.Equal(8 + i, sent.Count);
            Assert.Contains(field.Split(' ')[1], sent[^1].Text, StringComparison.Ordinal);
            Assert.DoesNotContain("#", sent[^1].Text, StringComparison.Ordinal);
        }

        Assert.Contains("That's the last about other sign-in settings that HomePort sends at once for now", sent[^1].Text, StringComparison.Ordinal);
        var summary = Assert.Single(throttle.Due(now + SecurityAlertThrottle.Window, now + SecurityAlertThrottle.Window), alert => alert.How is null);
        Assert.Equal(23, summary.Count);
        Assert.Contains("directory field8", summary.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"enabled":false}""", """{"enabled":true,"giveAdminRights":true,"changesWhoSignsIn":true}""", false)]
    [InlineData("""{"enabled":false}""", """{"enabled":true,"giveAdminRights":true,"changesWhoSignsIn":true}""", true)]
    [InlineData("""{"mode":"internal"}""", """{"mode":"both","giveAdminRights":true,"changesWhoSignsIn":true}""", false)]
    [InlineData("""{"mode":"internal"}""", """{"mode":"both","giveAdminRights":true,"changesWhoSignsIn":true}""", true)]
    public async Task Another_part_of_the_directory_set_while_it_is_off_alerts_when_it_is_used(string off, string on, bool byAnotherAfterARestart)
    {
        var (first, firstId, _) = await SignInTokenAsync(high: true);
        var (second, secondId, _) = await SignInTokenAsync(high: true);
        var alerts = new TokenAlerts(this, [firstId, secondId]);
        Assert.Single(await alerts.ChangeAsync("directory", first, DirectorySetUp));
        Assert.Empty(await alerts.ChangeAsync("directory", first, off));
        Assert.Empty(await alerts.ChangeAsync("directory", first, """{"baseDn":"dc=other,dc=example,dc=com"}"""));

        // Whoever turns it on, and after a restart too.
        if (byAnotherAfterARestart)
        {
            alerts.Restart();
        }
        else
        {
            second = first;
        }

        var used = Assert.Single(await alerts.ChangeAsync("directory", second, on));
        Assert.Contains("directory baseDn", used.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("#", used.Text, StringComparison.Ordinal);

        // As it is now has alerted, so off and on again says nothing new.
        Assert.Empty(await alerts.ChangeAsync("directory", second, off));
        Assert.Empty(await alerts.ChangeAsync("directory", second, on));

        // A change of something else names nothing either, and another server while it's used does alert.
        Assert.DoesNotContain("directory", Assert.Single(await alerts.ChangeAsync("sign-in", first, """{"maxLoginAttempts":20}""")).Text, StringComparison.Ordinal);
        Assert.Contains("directory hosts", Assert.Single(await alerts.ChangeAsync("directory", first, """{"hosts":["ldaps://other.example.com"],"bindPassword":"made-up","giveAdminRights":true,"changesWhoSignsIn":true}""")).Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Any order of changes by two tokens within ten minutes, with restarts: whenever the directory is used after one, whatever decides who signs
    /// in is either as it was at the last alert about it, or this change alerts and names every field that isn't. Only a token that had all its
    /// alerts about that kind of setting waits for the summary.
    /// </summary>
    [Fact]
    public async Task Whatever_the_order_nothing_else_decides_who_signs_in_without_an_alert()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var id = 9_200_000_000;
        var due = 0;
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            var (throttle, now, key) = (new SecurityAlertThrottle(), DateTime.UtcNow, RandomNumberGenerator.GetBytes(32));
            var (directory, groups) = (new DirectoryView(true, "both", "one", "", ""), new GroupsView(4, null));
            var (directoryThen, groupsThen) = (directory, groups);
            var alertsOf = new Dictionary<int, List<SecurityAlert>> { [1] = [], [2] = [] };
            var waiting = new Dictionary<int, HashSet<string>> { [1] = [], [2] = [] };
            for (var step = 0; step < 25; step++)
            {
                var (was, wasGroups) = (directory, groups);
                string Pick(params string[] of) => of[random.Next(of.Length)];
                var secret = false;
                switch (random.Next(8))
                {
                    case 0: directory = directory with { Enabled = !directory.Enabled }; break;
                    case 1: directory = directory with { Mode = Pick("internal", "both", "external") }; break;
                    case 2: directory = directory with { Host = Pick("one", "two", "three") }; break;
                    case 3: directory = directory with { BaseDn = Pick("", "dc=a", "dc=b") }; break;
                    case 4: directory = directory with { Suffix = Pick("", "@a.example.com") }; break;
                    case 6: secret = true; break;
                    case 5: groups = groups with { Staff = random.Next(2, 5) }; break;
                    default: groups = groups with { Everyone = Pick("", "4") is { Length: > 0 } text ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : null }; break;
                }

                var token = random.Next(1, 3);
                List<WeakerField> fields = [.. Changed("directory", was.Area, directory.Area), .. Changed("directory-groups", wasGroups.Area, groups.Area), .. secret ? [WeakerField.Replaced("directory bindPassword")] : Array.Empty<WeakerField>()];
                if (fields.Count == 0)
                {
                    continue;
                }

                var used = directory.Enabled && directory.Mode != "internal";
                var sent = new List<SecurityAlert>();
                await AuditAlerts.ClassifyAsync(
                    new ScanContext(db, new SecurityAlertSettings(), new FailedSignInCounter(), alert => sent.AddRange(throttle.TryPass(alert, now, out var extra) ? [.. extra, alert] : extra), new SecurityAlertState()),
                    new AuditEntry
                    {
                        Id = id++, Action = SignInChanges.ByTokenAction, Username = "alex", Via = $"api:{9300 + token}", Time = now,
                        Detail = $"API token {token} 'x': {string.Join(", ", fields.Select(field => MarkedBy(key, field).Saved))}{WeakerField.SavedInUse(used ? ["directory"] : [])}",
                    }, Cancel);

                string[] others =
                [
                    .. Changed("directory", directoryThen.Area, directory.Area).Select(field => field.Name),
                    .. Changed("directory-groups", groupsThen.Area, groups.Area).Select(field => field.Name),
                ];
                var after = alertsOf[token].Skip(SecurityAlertThrottle.OrdinaryPlaces).SelectMany(alert => alert.Subjects).Select(TokenFields.KindOf).ToHashSet(StringComparer.Ordinal);
                if (used && others.Length > 0)
                {
                    due++;
                    // Only when this token had the place of every one of these kinds: then the summary names them.
                    Assert.True(sent.Count == 1 || (sent.Count == 0 && others.Select(TokenFields.KindOf).All(after.Contains)), $"seed {seed}, step {step}: {string.Join(", ", others)}");
                }

                if (sent.Count > 0 && !used && !fields.Exists(field => TokenFields.PartOf(field.Name) is not null))
                {
                    // Only another secret while the directory is off: the rest is still to be told once it's used.
                    alertsOf[token].AddRange(sent);
                }
                else if (sent.Count > 0)
                {
                    Assert.All(others, name => Assert.Contains(name, sent[0].Text, StringComparison.Ordinal));
                    (directoryThen, groupsThen) = (directory, groups);
                    alertsOf[token].AddRange(sent);
                }
                else
                {
                    // Held back: the summary has to name all of it, the other token's too.
                    waiting[token].UnionWith(fields.Select(field => field.Name).Concat(used ? others : []));
                }

                now += TimeSpan.FromSeconds(random.Next(20));
                if (random.Next(10) == 0)
                {
                    // A real one makes the marks with another key from here on.
                    (throttle, key) = (Restarted(throttle), RandomNumberGenerator.GetBytes(32));
                }
            }

            var end = now + SecurityAlertThrottle.Window;
            var summaries = throttle.Due(end, end);
            foreach (var (token, names) in waiting.Where(pair => pair.Value.Count > 0))
            {
                var summary = Assert.Single(summaries, alert => alert.ThrottleKey.EndsWith($"api:{9300 + token}", StringComparison.Ordinal));
                Assert.All(names.Append($"API token {9300 + token} of alex"), name => Assert.Contains(name, summary.Text, StringComparison.Ordinal));
            }
        }

        Assert.True(due > 500, $"{due}");

        static WeakerField MarkedBy(byte[] key, WeakerField field) => field with { Now = Again(key, field.Now), Was = Again(key, field.Was) };

        static string? Again(byte[] key, string? mark) =>
            mark is null ? null : Convert.ToHexStringLower(HMACSHA256.HashData(key, System.Text.Encoding.UTF8.GetBytes(mark)))[..12];

        static IEnumerable<WeakerField> Changed<T>(string area, T before, T next)
            where T : class =>
            TokenFields.Of(typeof(T)).Select(field => TokenFields.After(area, JsonNamingPolicy.CamelCase.ConvertName(field.Name), before, next, asked: false)).Where(field => field.Now is not null);
    }

    /// <summary>
    /// Whatever two tokens did before, in any order and with restarts: the first time one of them makes a kind of setting weaker than it alerted,
    /// that alerts at once, and there's an end to how many there are.
    /// </summary>
    [Fact]
    public void Each_kinds_first_weakening_alerts_whatever_came_before()
    {
        // Every field a token can make weaker, as its entries name it, with the secrets.
        (string Area, Type Type)[] areas = [("sign-in", typeof(Web.Settings.SettingsApiEndpoints.SignInArea)), ("directory", typeof(Web.Settings.SettingsApiEndpoints.DirectoryArea)),
            ("directory-groups", typeof(Web.Settings.SettingsApiEndpoints.DirectoryGroupsArea)), (Sso, typeof(Web.Settings.SettingsApiEndpoints.SingleSignOnArea)),
            (Generic, typeof(Web.Settings.SettingsApiEndpoints.SingleSignOnProviderArea)), ("recovery", typeof(Web.Settings.SettingsApiEndpoints.RecoveryArea))];
        var fields = areas.SelectMany(area => TokenFields.Areas[area.Type].Where(rule => !rule.Harmless && rule.May == TokenMay.Change)
                .Select(rule => (Name: $"{area.Area} {JsonNamingPolicy.CamelCase.ConvertName(rule.Name)}", Number: rule.Level is not null)))
            .Append((Name: "directory bindPassword", Number: false)).Append((Name: $"{Generic} clientSecret", Number: false)).ToArray();
        var kinds = fields.Select(field => TokenFields.KindOf(field.Name)).ToHashSet(StringComparer.Ordinal);
        Assert.InRange(kinds.Count, 10, 13);
        var late = 0;
        for (var seed = 0; seed < 500; seed++)
        {
            var random = new Random(seed);
            var (throttle, now, mark) = (new SecurityAlertThrottle(), DateTime.UtcNow, 0);
            var (weakened, told, sentBy) = (new HashSet<(int, string)>(), new Dictionary<(int, string), long>(), new int[2]);
            for (var step = 0; step < 150; step++)
            {
                var token = random.Next(2);
                var changed = Enumerable.Range(0, random.Next(1, 3)).Select(_ => fields[random.Next(fields.Length)]).DistinctBy(field => field.Name).Select(field =>
                {
                    var weaker = random.Next(4) == 0;
                    if (field.Name.EndsWith("bindPassword", StringComparison.Ordinal) || field.Name.EndsWith("clientSecret", StringComparison.Ordinal))
                    {
                        return WeakerField.Replaced(field.Name);
                    }

                    return field.Number ? new WeakerField(field.Name, weaker, random.Next(1, 100)) : new WeakerField(field.Name, weaker, Now: $"{mark++}", Was: $"{mark++}");
                }).ToArray();
                var alert = ByToken(now, changed) with { ThrottleKey = $"token{token}" };
                // A number that's no weaker than what the token's last alert said is nothing new.
                var first = changed.Where(field => field.Weaker && !(field.Level <= told.GetValueOrDefault((token, field.Name), long.MinValue)) && weakened.Add((token, TokenFields.KindOf(field.Name)))).ToList();

                var sent = (throttle.TryPass(alert, now, out var extra) ? 1 : 0) + extra.Count;

                Assert.InRange(sent, first.Count > 0 ? 1 : 0, 1);
                if (sent > 0)
                {
                    late += first.Count > 0 && sentBy[token] >= SecurityAlertThrottle.OrdinaryPlaces ? 1 : 0;
                    sentBy[token]++;
                    foreach (var field in changed.Where(field => field.Level is not null))
                    {
                        told[(token, field.Name)] = field.Level!.Value;
                    }
                }

                now += TimeSpan.FromSeconds(random.Next(8) / 2.0);
                throttle = random.Next(20) == 0 ? Restarted(throttle) : throttle;
            }

            Assert.All(sentBy, count => Assert.InRange(count, 0, SecurityAlertThrottle.OrdinaryPlaces + kinds.Count));
        }

        Assert.True(late > 1000, $"{late}");
    }

    /// <summary>Each new value of a secret is news, in as many places as anything else gets, and one sent back masked is no change.</summary>
    [Fact]
    public async Task Every_replaced_secret_counts_and_a_masked_one_does_not()
    {
        var (token, id, _) = await SignInTokenAsync(high: true);
        var alerts = new TokenAlerts(this, [id]);
        Assert.Contains("directory bindPassword (may be weaker)", Assert.Single(await alerts.ChangeAsync("directory", token, DirectorySetUp)).Text, StringComparison.Ordinal);

        const string Secret = $$"""{"bindPassword":"made-up-{0}","giveAdminRights":true,"changesWhoSignsIn":true}""";
        var sent = new List<SecurityAlert>();
        for (var i = 0; i < 12; i++)
        {
            sent.AddRange(await alerts.ChangeAsync("directory", token, Secret.Replace("{0}", $"{i}", StringComparison.Ordinal)));
        }

        // The rest of the ordinary places, and one more for the kind.
        Assert.Equal(SecurityAlertThrottle.OrdinaryPlaces, sent.Count);
        Assert.Contains("the last about a password or client secret", sent[^1].Text, StringComparison.Ordinal);

        alerts = new TokenAlerts(this, [id]);
        await alerts.ChangeAsync("directory", token, Secret.Replace("{0}", "a", StringComparison.Ordinal));
        var masked = await alerts.ChangeAsync("directory", token, $$"""{"baseDn":"dc=other,dc=example,dc=com","bindPassword":"{{SecretStore.Masked}}","giveAdminRights":true,"changesWhoSignsIn":true}""");
        Assert.DoesNotContain("bindPassword", Assert.Single(masked).Text, StringComparison.Ordinal);

        var details = (await _factory.AuditAsync(SignInChanges.ByTokenAction)).Select(entry => entry.Detail!).ToList();
        Assert.DoesNotContain(details, detail => detail.Contains("made-up", StringComparison.Ordinal));
        var marks = details.SelectMany(detail => System.Text.RegularExpressions.Regex.Matches(detail, "bindPassword \\(weaker #([0-9a-f]{12}) was #([0-9a-f]{12})\\)").SelectMany(match => new[] { match.Groups[1].Value, match.Groups[2].Value })).ToList();
        Assert.Equal(28, marks.Count);
        Assert.Distinct(marks);
    }

    /// <summary>
    /// Every kind of alert that shares a key with others, so a second one can be held back: the summary names what that one would have,
    /// who did it included. All the others have a key of their own for each entry.
    /// </summary>
    [Fact]
    public async Task A_summary_names_what_the_alerts_it_stands_for_would_have()
    {
        var admin = await _factory.AddUserAsync("summary-admin", GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = DateTime.UtcNow;
        await _factory.UpdateAsync(async setup =>
        {
            string[] addresses = ["192.0.2.1", "198.51.100.1", "203.0.113.3"];
            setup.Sessions.AddRange(addresses.Select((address, i) => new Session
            {
                Id = $"summary-{i + 1}", UserId = admin.Id, Created = now.AddHours(i - 5), LastSeen = now, Expires = now.AddDays(1), UserAgent = "Test", IpAddress = address,
            }));
            await setup.SaveChangesAsync(Cancel);
        });
        var id = 9_400_000_000;
        AuditEntry Entry(string action, string detail, string by, string? via = null, int? user = null, string? session = null) => new() { SessionId = session, Id = id++, Action = action, Detail = detail, Username = by, Via = via, UserId = user, Time = now };
        async Task<SecurityAlert> OfAsync(AuditEntry entry)
        {
            var raised = new List<SecurityAlert>();
            var state = new SecurityAlertState { GateOn = true, Admins = { [admin.Id] = GroupLevels.Admin } };
            var scan = new ScanContext(db, new SecurityAlertSettings { FailedSignInCount = 2 }, new FailedSignInCounter(), raised.Add, state);
            await AuditAlerts.ClassifyAsync(scan, entry, Cancel);
            if (entry.Action == "signin.failed")
            {
                await AuditAlerts.ClassifyAsync(scan, entry, Cancel);
            }

            AuditAlerts.RaiseFailures(scan.FailureAlerts, now, raised.Add);
            return Assert.Single(raised);
        }

        (string What, SecurityAlert First, SecurityAlert Held, string[] Names)[] pairs =
        [
            ("SHIP held", await OfAsync(Entry(Web.Auth.ShipDirectory.ShipFollower.HeldAction, "Would lose access: one", "first")),
                await OfAsync(Entry(Web.Auth.ShipDirectory.ShipFollower.HeldAction, "Would lose access: two", "second")), ["Would lose access: two", "second"]),
            ("SHIP match", await OfAsync(Entry(Web.Auth.ShipDirectory.ShipFollower.MatchAction, "The same user name: one", "first")),
                await OfAsync(Entry(Web.Auth.ShipDirectory.ShipFollower.MatchAction, "The same user name: two", "second")), ["The same user name: two", "second"]),
            ("SHIP switch", await OfAsync(Entry(Web.Auth.ShipDirectory.ShipSwitch.OnAction, "x", "first")), await OfAsync(Entry(Web.Auth.ShipDirectory.ShipSwitch.OffAction, "x", "second")), ["turning it off", "second"]),
            ("SHIP failed", await OfAsync(Entry(Web.Auth.ShipDirectory.ShipSync.FailedAction, "No answer.", "first")), await OfAsync(Entry(Web.Auth.ShipDirectory.ShipSync.FailedAction, "Wrong key.", "second")), ["Wrong key.", "second"]),
            ("alerts off", await OfAsync(Entry(SecurityAlertsAdmin.SourceOffAction, "Switched off ship alerts", "first", "api:9401")) with { Kinds = [] },
                await OfAsync(Entry(SecurityAlertsAdmin.SourceOffAction, "Switched off rigging alerts", "second", "api:9401")) with { Kinds = [] }, ["rigging alerts", "API token 9401 of second"]),
            ("trusted", await OfAsync(Entry(Web.ApiTokens.ApiTokenTrust.AppliedAction, "x", "first", "api:9402")), await OfAsync(Entry(Web.ApiTokens.ApiTokenTrust.AppliedAction, "x", "second", "api:9402")), ["API token 9402 of second"]),
            ("import", await OfAsync(Entry("import.organizr", "x", "first")), await OfAsync(Entry("import.organizr", "x", "second")), ["second"]),
            ("sign-in settings", await OfAsync(Entry(SignInChanges.ByTokenAction, "API token 9403 'x': sign-in layout", "first", "api:9403")),
                await OfAsync(Entry(SignInChanges.ByTokenAction, "API token 9403 'x': sign-in layout", "second", "api:9403")), ["sign-in layout", "API token 9403 of second"]),
            ("words", await OfAsync(Entry(SignInChanges.ByTokenAction, "API token 9404 'x': sign-in title", "first", "api:9404")),
                await OfAsync(Entry(SignInChanges.ByTokenAction, "API token 9404 'x': sign-in text", "second", "api:9404")), ["sign-in text", "API token 9404 of second"]),
            ("failures", await OfAsync(Entry("signin.failed", "ip=198.51.100.1", "summary-admin", user: admin.Id)), await OfAsync(Entry("signin.failed", "ip=198.51.100.2", "summary-admin", user: admin.Id)), ["summary-admin", "198.51.100.2"]),
            ("lockout", await OfAsync(Entry(AuditAlerts.LockoutAction, "ip=198.51.100.1", "summary-admin", user: admin.Id)), await OfAsync(Entry(AuditAlerts.LockoutAction, "ip=198.51.100.2", "summary-admin", user: admin.Id)), ["summary-admin", "198.51.100.2"]),
            ("local account", await OfAsync(Entry(LocalAccount.WrongCodeAction, "ip=198.51.100.1", "local")), await OfAsync(Entry(LocalAccount.WrongCodeAction, "ip=198.51.100.2", "local")), ["local", "198.51.100.2"]),
            ("new device", await OfAsync(Entry("signin.ok", "ip=198.51.100.1", "summary-admin", user: admin.Id, session: "summary-2")),
                await OfAsync(Entry("signin.ok", "ip=203.0.113.3", "summary-admin", user: admin.Id, session: "summary-3")), ["summary-admin", "203.0.113.0/24", "203.0.113.3"]),
            ("second step off", await OfAsync(Entry("user.2fa.off", "x", "summary-admin", user: admin.Id)), await OfAsync(Entry("user.2fa.off", $"User {admin.Id} 'summary-admin'", "second", user: admin.Id + 1000)), ["summary-admin", "second"]),
            ("password reset", await OfAsync(Entry("user.password-reset", $"User {admin.Id} 'summary-admin'", "first", "api:9405", 1)),
                await OfAsync(Entry("user.password-reset", $"User {admin.Id} 'summary-admin'", "first", "api:9405", 1)), ["summary-admin", "by a script (API token 9405 of first)"]),
            ("API key", await OfAsync(Entry(AuditAlerts.ApiKeyAction, "x", "first")), await OfAsync(Entry(AuditAlerts.ApiKeyAction, "x", "second")), ["second"]),
            ("gate", AuditAlerts.GateOff(Entry("gate.proxy", "x", "first"), now), AuditAlerts.GateOff(Entry("gate.proxy", "x", "second"), now), ["second"]),
            ("tls", AuditAlerts.TlsWeakened("Directory", now, "ldap", Entry("x", "x", "first")), AuditAlerts.TlsWeakened("Directory", now, "ldap", Entry("x", "x", "second")), ["Directory", "second"]),
            ("new admin", (await AuditAlerts.NewAdminAsync(db, admin.Id, admin.Username, GroupLevels.CoAdmin, "first", now, null, Cancel)).Alert,
                (await AuditAlerts.NewAdminAsync(db, admin.Id, admin.Username, GroupLevels.Admin, "second", now, null, Cancel)).Alert, ["summary-admin as an Admin", "second"]),
        ];

        foreach (var (what, first, held, names) in pairs)
        {
            var throttle = new SecurityAlertThrottle();
            Assert.True(throttle.TryPass(first, now, out _), what);
            Assert.False(throttle.TryPass(held, now, out var extra), what);
            Assert.True(extra.Count == 0, what);
            var summary = Assert.Single(Restarted(throttle).Due(now + SecurityAlertThrottle.Window, now + SecurityAlertThrottle.Window));
            var said = $"{summary.Title} {summary.Text}";
            Assert.All([.. names, .. held.Subjects, .. new[] { held.By ?? held.Account, held.Address, held.How }.OfType<string>()], name => Assert.True(said.Contains(name, StringComparison.Ordinal), $"{what}: {name} isn't in {said}"));
        }
    }

    /// <summary>
    /// A change of the address settings or of HomePort's own HTTPS alerts each time and is never held back, whoever made it, and nothing
    /// of the kind holds another back. What happens to one on trial afterwards (kept, undone, back to the Compose values) is no alert.
    /// </summary>
    [Theory]
    [InlineData(Web.Address.AddressChanges.UpdateAction, null, true)]
    [InlineData(Web.Address.AddressChanges.UpdateAction, "api:9411", true)]
    [InlineData(Web.Address.AddressChanges.UpdateAction, "plan:summary", true)]
    [InlineData(Web.Https.HttpsAdmin.UpdateAction, null, true)]
    [InlineData(Web.Https.HttpsAdmin.ResetAction, null, true)]
    [InlineData(Web.Address.AddressChanges.ConfirmAction, null, false)]
    [InlineData(Web.Address.AddressChanges.UndoAction, null, false)]
    [InlineData(Web.Address.AddressChanges.UndoAction, "api:9411", false)]
    [InlineData(Web.Address.AddressChanges.ResetAction, null, false)]
    public async Task Each_change_of_the_address_or_https_alerts_by_itself(string action, string? via, bool alerts)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = DateTime.UtcNow;
        var throttle = new SecurityAlertThrottle();
        var raised = new List<SecurityAlert>();
        var scan = new ScanContext(db, new SecurityAlertSettings(), new FailedSignInCounter(), raised.Add, new SecurityAlertState { GateOn = true });
        const int Changes = SecurityAlertThrottle.OrdinaryPlaces + 2;
        for (var i = 0; i < Changes; i++)
        {
            await AuditAlerts.ClassifyAsync(scan, new AuditEntry { Id = 9_500_000_000 + i, Action = action, Detail = "Trusted proxies", Username = "somebody", Via = via, Time = now }, Cancel);
        }

        Assert.Equal(alerts ? Changes : 0, raised.Count);
        Assert.All(raised, alert =>
        {
            Assert.True(alert.Always);
            Assert.Contains("somebody", alert.Text, StringComparison.Ordinal);
            Assert.True(via != "api:9411" || alert.Text.Contains("API token 9411 of somebody", StringComparison.Ordinal), alert.Text);
            Assert.True(throttle.TryPass(alert, now, out var extra) && extra.Count == 0);
        });
    }

    private sealed record DirectoryView(bool Enabled, string Mode, string Host, string BaseDn, string Suffix)
    {
        public Web.Settings.SettingsApiEndpoints.DirectoryArea Area => new() { Enabled = Enabled, Mode = Mode, Hosts = [Host + ".example.com"], BaseDn = BaseDn, UserSuffix = Suffix };
    }

    private sealed record GroupsView(int Staff, int? Everyone)
    {
        public Web.Settings.SettingsApiEndpoints.DirectoryGroupsArea Area => new() { Enabled = true, Mappings = new() { ["staff"] = Staff }, DefaultGroupId = Everyone };
    }

    // As the watcher's file brings it back.
    private static SecurityAlertThrottle Restarted(SecurityAlertThrottle before)
    {
        var path = Path.Combine(Path.GetTempPath(), $"homeport-{Guid.NewGuid():N}.json");
        try
        {
            new SecurityAlertState { Throttle = before.Checkpoint() }.Save(path);
            var after = new SecurityAlertThrottle();
            after.Restore(SecurityAlertState.Load(path)!.Throttle);
            return after;
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Changes by these tokens through the API, and what the alerts make of their entries.</summary>
    private sealed class TokenAlerts(SettingsApiTests tests, int[] tokens)
    {
        private SecurityAlertThrottle _throttle = new();
        private long _seen;

        public void Restart() => _throttle = Restarted(_throttle);

        public void StartAgain() => _throttle = new();

        public List<SecurityAlert> Summaries() => _throttle.Due(DateTime.UtcNow + SecurityAlertThrottle.Window, DateTime.UtcNow + SecurityAlertThrottle.Window);

        public async Task<List<SecurityAlert>> ChangeAsync(string area, string token, string body)
        {
            using var saved = await tests.PatchAsync(area, token, body, (await tests.GetAsync(area, token)).ETag);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Cancel));
            var sent = new List<SecurityAlert>();
            await using var scope = tests._factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var scan = new ScanContext(db, new SecurityAlertSettings(), new FailedSignInCounter(),
                alert => sent.AddRange(_throttle.TryPass(alert, DateTime.UtcNow, out var extra) ? [.. extra, alert] : extra), new SecurityAlertState());
            var via = tokens.Select(id => $"api:{id}").ToList();
            foreach (var entry in await db.AuditLog.AsNoTracking().Where(a => a.Id > _seen && a.Action == SignInChanges.ByTokenAction && via.Contains(a.Via!)).OrderBy(a => a.Id).ToListAsync(Cancel))
            {
                _seen = entry.Id;
                await AuditAlerts.ClassifyAsync(scan, entry, Cancel);
            }

            return sent;
        }
    }

    [Fact]
    public void What_was_held_back_comes_after_a_restart_at_its_time_or_at_once_when_that_is_past()
    {
        var now = DateTime.UtcNow;
        var throttle = new SecurityAlertThrottle();
        bool Raise(SecurityAlertThrottle with, WeakerField field) => with.TryPass(new SecurityAlert(SecurityEvent.ProtectionOff, "Changed", "Changed.", now, "token")
        {
            Always = true, NameAgain = true, Subjects = [field.Name], Kinds = [field.Name], Weakened = field.Weaker ? [field] : [], Numbers = field.Level is null ? [] : [field],
        }, now, out _);
        Assert.True(Raise(throttle, new("sign-in maxLoginAttempts", true, 20)));
        Assert.False(Raise(throttle, new("sign-in maxLoginAttempts", true, 15)));

        var after = Restarted(throttle);
        Assert.Empty(after.Due(now, now));
        // The same window goes on: nothing new goes out, something weaker than the last alert does.
        Assert.False(Raise(after, new("sign-in maxLoginAttempts", true, 20)));
        Assert.True(Raise(after, new("sign-in maxLoginAttempts", true, 30)));
        var later = now + SecurityAlertThrottle.Window;
        var summary = Assert.Single(after.Due(later, later));
        Assert.Equal((2, true), (summary.Count, summary.Always));
        Assert.Contains("These got or may have got weaker: sign-in maxLoginAttempts (up to 20).", summary.Text, StringComparison.Ordinal);
        Assert.Empty(Restarted(after).Due(later, later));

        Assert.Equal(1, Assert.Single(Restarted(throttle).Due(later.AddHours(3), later.AddHours(3))).Count);
    }

    private static SecurityAlert ByToken(DateTime at, params WeakerField[] fields) => new(SecurityEvent.ProtectionOff, "Changed", "Changed.", at, "token")
    {
        Always = true, NameAgain = true, Subjects = [.. fields.Select(field => field.Name)], Kinds = [.. fields.Select(field => field.Name)], Weakened = [.. fields.Where(field => field.Weaker)],
        Numbers = [.. fields.Where(field => field.Level is not null)],
    };

    /// <summary>
    /// One token's change of the directory waits for its summary, and another that had all its alerts then switches the directory on: the
    /// summary of that one names the change too, and the next alert about it still does.
    /// </summary>
    [Fact]
    public void A_summary_names_what_another_token_changed_before_the_directory_was_switched_on()
    {
        var now = DateTime.UtcNow;
        var throttle = new SecurityAlertThrottle();
        int Sent(string token, SecurityAlert alert) => (throttle.TryPass(alert with { ThrottleKey = token }, now, out var extra) ? 1 : 0) + extra.Count;
        SecurityAlert Directory(string field, string was, string next, params string[] inUse) =>
            ByToken(now, new WeakerField(field, Now: next, Was: was)) with { WhoSignsIn = [new WeakerField(field, Now: next, Was: was)], InUse = inUse };

        // The second token has no place left, the one for the directory included.
        Assert.Equal(7, Enumerable.Range(0, 7).Sum(i => Sent("second", ByToken(now, new WeakerField($"sign-in field{i}")))));
        Assert.Equal(1, Sent("second", ByToken(now, new WeakerField("directory enabled", true, Now: "x", Was: "y"))));

        Assert.Equal(1, Sent("first", Directory("directory hosts", "one", "two")));
        Assert.Equal(0, Sent("first", Directory("directory hosts", "two", "three")));
        Assert.Equal(0, Sent("second", Directory("directory enabled", "off", "on", "directory")));

        var summary = Assert.Single(Restarted(throttle).Due(now + SecurityAlertThrottle.Window, now + SecurityAlertThrottle.Window), alert => alert.ThrottleKey == "second");
        Assert.Contains("directory hosts", summary.Text, StringComparison.Ordinal);
        Assert.Contains("directory enabled", summary.Text, StringComparison.Ordinal);

        Assert.True(throttle.TryPass(Directory("directory mode", "internal", "both", "directory") with { ThrottleKey = "third" }, now, out var full) || full.Count == 1);
        Assert.Contains("directory hosts", Assert.Single(full).Text, StringComparison.Ordinal);
    }

    /// <summary>The count of a window goes on after a restart, also when nothing was held back before it.</summary>
    [Fact]
    public void A_restart_doesnt_start_the_limit_again()
    {
        var now = DateTime.UtcNow;
        var throttle = new SecurityAlertThrottle();
        int Sent(SecurityAlert alert) => (throttle.TryPass(alert, now, out var extra) ? 1 : 0) + extra.Count;
        Assert.Equal(7, Enumerable.Range(0, 7).Sum(i => Sent(ByToken(now, new WeakerField($"sign-in field{i}")))));

        throttle = Restarted(throttle);
        Assert.Equal(0, Enumerable.Range(7, 9).Sum(i => Sent(ByToken(now, new WeakerField($"sign-in field{i}")))));
        Assert.Equal(1, Sent(ByToken(now, new WeakerField("sign-in maxLoginAttempts", true, 20))));
        throttle = Restarted(throttle);
        Assert.Equal(0, Enumerable.Range(21, 9).Sum(i => Sent(ByToken(now, new WeakerField("sign-in maxLoginAttempts", true, i)))));
        Assert.Equal(1, Sent(ByToken(now, new WeakerField("directory hosts", true, Now: "a", Was: "b"))));

        // So does the one on failed sign-ins, for all accounts together.
        SecurityAlert Failed(int i) => new(SecurityEvent.FailedSignIns, "Failed", "Failed.", now, $"failed:{i}");
        Assert.Equal(SecurityAlertThrottle.FailureCap, Enumerable.Range(0, SecurityAlertThrottle.FailureCap).Sum(i => Sent(Failed(i))));
        throttle = Restarted(throttle);
        Assert.False(throttle.TryPass(Failed(99), now, out var note));
        Assert.Equal(SecurityAlertThrottle.ManyFailuresKey, Assert.Single(note).ThrottleKey);

        now += SecurityAlertThrottle.Window;
        Assert.Single(throttle.Due(now, now), summary => summary.ThrottleKey == "token");
        Assert.Equal(1, Sent(ByToken(now, new WeakerField("sign-in field1"))));
    }

    /// <summary>Weaker than what people heard last, not than the worst they ever heard.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_number_is_compared_with_the_last_alert(bool restart)
    {
        var now = DateTime.UtcNow;
        var throttle = new SecurityAlertThrottle();
        bool Raise(params WeakerField[] fields)
        {
            var passed = throttle.TryPass(ByToken(now, fields), now, out _);
            throttle = restart ? Restarted(throttle) : throttle;
            return passed;
        }

        static WeakerField Attempts(int number, bool weaker = true) => new("sign-in maxLoginAttempts", weaker, number);
        Assert.True(Raise(Attempts(50)));
        Assert.False(Raise(Attempts(5, weaker: false)));
        Assert.True(Raise(Attempts(20), new("sign-in layout")));
        Assert.False(Raise(Attempts(20)));
        Assert.True(Raise(Attempts(30)));
        // One that went out with a stricter number counts the same.
        Assert.True(Raise(Attempts(20, weaker: false), new("sign-in rememberMeDays")));
        Assert.False(Raise(Attempts(5, weaker: false)));
        Assert.False(Raise(Attempts(15)));
        Assert.True(Raise(Attempts(25)));
    }

    /// <summary>The marks are for the alerts only: every way the audit log leaves HomePort goes without them.</summary>
    [Fact]
    public async Task The_marks_stay_in_HomePort()
    {
        var (token, id, owner) = await SignInTokenAsync(high: true, [.. SignInScopes, AgentScopes.AuditRead]);
        using (var saved = await PatchAsync("directory", token, DirectorySetUp, (await GetAsync("directory", token)).ETag))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var stored = (await db.AuditLog.AsNoTracking().SingleAsync(a => a.Action == SignInChanges.ByTokenAction, Cancel)).Detail!;
        Assert.Contains("directory hosts (weaker #", stored, StringComparison.Ordinal);
        Assert.EndsWith(" (in use: directory)", stored, StringComparison.Ordinal);
        string[] marks = [.. System.Text.RegularExpressions.Regex.Matches(stored, "#([0-9a-f]{12})").Select(match => match.Groups[1].Value), "(in use:"];

        using var admin = await _factory.SignedInClientAsync(owner);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/mcp", UriKind.Relative))
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"homeport_get","arguments":{"path":"audit"}}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
        using var agent = _factory.AnonymousClient();
        using var mcp = await agent.SendAsync(request, Cancel);
        foreach (var (name, text) in new[]
        {
            ("csv", await admin.GetStringAsync(new Uri("/admin/audit/export", UriKind.Relative), Cancel)),
            ("mcp", await mcp.Content.ReadAsStringAsync(Cancel)),
            ("page", await admin.GetStringAsync(new Uri("/admin/audit", UriKind.Relative), Cancel)),
            ("overview", await admin.GetStringAsync(new Uri("/admin", UriKind.Relative), Cancel)),
        })
        {
            Assert.True(name == "overview" || text.Contains("directory hosts", StringComparison.Ordinal), $"{name}: {text[..Math.Min(text.Length, 500)]}");
            Assert.All(marks, mark => Assert.False(text.Contains(mark, StringComparison.Ordinal), $"{name}: {mark}"));
        }
    }

    /// <summary>An entry that's cut off would lose what the alerts compare by.</summary>
    [Fact]
    public void The_entry_of_a_change_of_every_field_fits()
    {
        foreach (var (type, areas) in new (Type, string[])[]
        {
            (typeof(Web.Settings.SettingsApiEndpoints.DirectoryArea), ["directory"]), (typeof(Web.Settings.SettingsApiEndpoints.DirectoryGroupsArea), ["directory-groups"]),
            (typeof(Web.Settings.SettingsApiEndpoints.SingleSignOnArea), [Sso]), (typeof(Web.Settings.SettingsApiEndpoints.SingleSignOnProviderArea), [.. OidcPresets.All.Select(preset => $"{Sso}/{preset.Id}")]),
            (typeof(Web.Settings.SettingsApiEndpoints.SignInArea), ["sign-in"]), (typeof(Web.Settings.SettingsApiEndpoints.RecoveryArea), ["recovery"]),
        })
        {
            foreach (var area in areas)
            {
                // No token can change these.
                var fields = TokenFields.Of(type).Where(field => TokenFields.Areas[type].Single(rule => rule.Name == field.Name).May != TokenMay.Nothing)
                    .Select(field => $"{area} {JsonNamingPolicy.CamelCase.ConvertName(field.Name)}")
                    .Select(name => new WeakerField(name, true, Now: "0123456789ab", Was: "0123456789ab").Saved).Append($"{area} clientSecret");
                var text = Web.Admin.AdminAudit.Describe("API token", int.MaxValue, new string('x', 100), fields) + WeakerField.SavedInUse(TokenFields.Parts);
                Assert.True(text.Length <= 2000, $"{area}: {text.Length}");
            }
        }
    }

    /// <summary>The same mappings in another order give everybody the same, so they're no change to the alerts.</summary>
    [Fact]
    public void Other_mappings_may_be_weaker_and_the_same_in_another_order_are_no_change()
    {
        static WeakerField Directory(string before, string after) => TokenFields.After("directory-groups", "mappings", GroupsOf(before), GroupsOf(after), asked: false);
        static WeakerField SignOn(string before, string after) => TokenFields.After(Sso, "groupMappings", SignOnOf(before), SignOnOf(after), asked: false);

        foreach (var change in new[] { Directory, SignOn })
        {
            var same = change("""{"staff":3,"friends":4}""", """{"friends":4,"staff":3}""");
            Assert.Equal((true, false, null), (same.SameEffect, same.Weaker, same.Now));
            Assert.Equal(same, WeakerField.Read(same.Saved));
            // Any real change may give somebody more rights, also one that looks stricter: an account may keep what it had.
            foreach (var after in new[] { """{"friends":3,"staff":4}""", """{"staff":3}""", """{"staff":4,"friends":4}""", "{}" })
            {
                var changed = change("""{"staff":3,"friends":4}""", after);
                Assert.True(changed is { Weaker: true, Now: not null }, after);
                Assert.Equal(changed, WeakerField.Read(changed.Saved));
                Assert.Equal(changed.Words, WeakerField.WithoutMarks(changed.Saved));
            }
        }

        // Of two spellings of one name single sign-on takes the first, so there the order does count.
        Assert.True(SignOn("""{"staff":4,"Staff":2}""", """{"Staff":2,"staff":4}""") is { Weaker: true, Now: not null });
    }

    /// <summary>
    /// Mappings in another order are stored and in the audit log, and there's nothing to alert about: in every mode somebody gets the same group.
    /// What's stored as it was isn't even in the log.
    /// </summary>
    [Theory]
    [InlineData("directory-groups", "mappings", null)]
    [InlineData(Sso, "groupMappings", OidcSettings.ModeFirst)]
    [InlineData(Sso, "groupMappings", OidcSettings.ModeHighest)]
    [InlineData(Sso, "groupMappings", OidcSettings.ModeLowest)]
    [InlineData(Generic, "groupMappings", null)]
    public async Task Mappings_in_another_order_are_in_the_audit_log_and_alert_nobody(string area, string field, string? mode)
    {
        var (token, id, _) = await SignInTokenAsync(high: true);
        if (mode is not null)
        {
            using var saved = await PatchAsync(area, token, $$"""{"groupMappingMode":"{{mode}}"}""", (await GetAsync(area, token)).ETag);
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Cancel));
        }

        var alerts = new TokenAlerts(this, [id]);
        await alerts.ChangeAsync(area, token, $$$"""{"{{{field}}}":{"staff":3,"friends":4}}""");
        // With nothing told yet, anything that counts would alert.
        alerts.StartAgain();
        Assert.Empty(await alerts.ChangeAsync(area, token, $$$"""{"{{{field}}}":{"friends":4,"staff":3}}"""));
        Assert.Empty(alerts.Summaries());
        var logged = await _factory.AuditAsync(SignInChanges.ByTokenAction);
        Assert.Contains($": {area} {field} (same effect)", logged.MaxBy(entry => entry.Id)!.Detail, StringComparison.Ordinal);
        Assert.Equal("friends staff", string.Join(' ', (await GetAsync(area, token)).View.GetProperty(field).EnumerateObject().Select(mapping => mapping.Name)));

        // The same once more with spaces that aren't stored.
        Assert.Empty(await alerts.ChangeAsync(area, token, $$$"""{"{{{field}}}":{" friends ":4,"staff":3}}"""));
        Assert.Equal(logged.Count, (await _factory.AuditAsync(SignInChanges.ByTokenAction)).Count);

        foreach (var groups in new[] { new[] { "staff", "friends" }, ["friends", "staff"], ["staff"], ["others"] })
        {
            Assert.Equal(GroupMapper.Map(groups, new Dictionary<string, int> { ["staff"] = 3, ["friends"] = 4 }, mode ?? OidcSettings.ModeFirst),
                GroupMapper.Map(groups, new Dictionary<string, int> { ["friends"] = 4, ["staff"] = 3 }, mode ?? OidcSettings.ModeFirst));
        }

        // With something else in the same save only that alerts.
        var other = Assert.Single(await alerts.ChangeAsync(area, token, area == Generic ? """{"groupMappings":{"staff":3,"friends":4},"signOutAtProvider":true}"""
            : $$$"""{"{{{field}}}":{"staff":3,"friends":4},"defaultGroupId":3}"""));
        Assert.DoesNotContain(field, other.Text, StringComparison.Ordinal);
    }

    /// <summary>The same goes for everything else that helps decide which group people get.</summary>
    [Theory]
    [InlineData(4, 999, "first", "first", true, true, "defaultGroupId")]
    [InlineData(4, null, "first", "first", true, true, "defaultGroupId")]
    [InlineData(4, 4, "highest_privilege", "lowest_privilege", true, true, "groupMappingMode")]
    [InlineData(4, 4, "first", "first", true, false, "updateGroupsOnLogin")]
    [InlineData(4, 4, "first", "first", false, true, "updateGroupsOnLogin")]
    public void Whatever_decides_peoples_group_may_be_weaker(int? group, int? groupAfter, string mode, string modeAfter, bool update, bool updateAfter, string field)
    {
        static Web.Settings.SettingsApiEndpoints.SingleSignOnArea Of(int? group, string mode, bool update) => new() { DefaultGroupId = group, GroupMappingMode = mode, UpdateGroupsOnLogin = update };
        var (before, after) = (Of(group, mode, update), Of(groupAfter, modeAfter, updateAfter));

        Assert.True(TokenFields.After(Sso, field, before, after, asked: false).Weaker);
        Assert.False(TokenFields.After(Sso, field, before, before, asked: true).Weaker);
    }

    private static Web.Settings.SettingsApiEndpoints.DirectoryGroupsArea GroupsOf(string mappings) =>
        new() { Enabled = true, Mappings = JsonSerializer.Deserialize<Dictionary<string, int>>(mappings), DefaultGroupId = 4 };

    private static Web.Settings.SettingsApiEndpoints.SingleSignOnArea SignOnOf(string mappings) => new() { GroupMappings = JsonSerializer.Deserialize<Dictionary<string, int>>(mappings), DefaultGroupId = 4 };

    [Fact]
    public async Task Less_signing_out_and_other_groups_for_people_may_be_weaker()
    {
        var (token, id, _) = await SignInTokenAsync(high: true);
        foreach (var (area, body, expected) in new[]
        {
            (Generic, """{"signOutAtProvider":true,"backChannelLogout":true,"frontChannelLogout":true}""", ""),
            (Generic, """{"signOutAtProvider":false,"backChannelLogout":false,"frontChannelLogout":false}""", "signOutAtProvider backChannelLogout frontChannelLogout"),
            (Sso, """{"defaultGroupId":3}""", "defaultGroupId"), (Sso, """{"defaultGroupId":4}""", "defaultGroupId"), (Sso, """{"defaultGroupId":null}""", "defaultGroupId"),
            (Generic, """{"groupMappings":{"staff":3}}""", "groupMappings"), (Generic, """{"groupMappings":{"staff":4}}""", "groupMappings"),
            ("directory-groups", """{"defaultGroupId":4}""", "defaultGroupId"), ("directory-groups", """{"defaultGroupId":3}""", "defaultGroupId"), ("directory-groups", """{"defaultGroupId":4}""", "defaultGroupId"),
            ("recovery", """{"registrationGroupId":4}""", ""), ("recovery", """{"registrationGroupId":3}""", "registrationGroupId"), ("recovery", """{"registrationGroupId":null}""", ""),
        })
        {
            using var saved = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{area} {body}: {await saved.Content.ReadAsStringAsync(Cancel)}");
            var detail = (await _factory.AuditAsync(SignInChanges.ByTokenAction)).MaxBy(entry => entry.Id)!.Detail!;
            var fields = detail[(detail.LastIndexOf("': ", StringComparison.Ordinal) + 3)..];
            WeakerField.TakeInUse(ref fields);
            Assert.Equal(expected, string.Join(' ', fields.Split(", ").Select(WeakerField.Read).Where(field => field.Weaker).Select(field => field.Name.Split(' ')[1])));
        }
    }

    [Fact]
    public async Task A_change_that_makes_something_weaker_than_what_alerted_last_alerts_again()
    {
        var (token, id, _) = await SignInTokenAsync(high: true);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var throttle = new SecurityAlertThrottle();
        var sent = new List<SecurityAlert>();
        var scan = new ScanContext(db, new SecurityAlertSettings(), new FailedSignInCounter(), alert =>
        {
            var passed = throttle.TryPass(alert, DateTime.UtcNow, out var extra);
            sent.AddRange(extra);
            if (passed)
            {
                sent.Add(alert);
            }
        }, new SecurityAlertState());
        var seen = 0L;

        // Whether the change alerted, and the audit entry never has what was sent.
        async Task<string?> ChangeAsync(string area, string body)
        {
            using var saved = await PatchAsync(area, token, body, (await GetAsync(area, token)).ETag);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Cancel));
            sent.Clear();
            foreach (var entry in await db.AuditLog.AsNoTracking().Where(a => a.Id > seen && a.Via == $"api:{id}").OrderBy(a => a.Id).ToListAsync(Cancel))
            {
                seen = entry.Id;
                if (entry.Action == SignInChanges.ByTokenAction)
                {
                    Assert.DoesNotContain("example", entry.Detail, StringComparison.Ordinal);
                }

                await AuditAlerts.ClassifyAsync(scan, entry, Cancel);
            }

            return sent.Count == 0 ? null : Assert.Single(sent).Text;
        }

        // A number: only when it goes further than it did in an alert.
        Assert.Contains("sign-in maxLoginAttempts (weaker: up to 20)", await ChangeAsync("sign-in", """{"maxLoginAttempts":20}"""), StringComparison.Ordinal);
        Assert.Null(await ChangeAsync("sign-in", """{"maxLoginAttempts":5}"""));
        Assert.Null(await ChangeAsync("sign-in", """{"maxLoginAttempts":15}"""));
        Assert.Null(await ChangeAsync("sign-in", """{"maxLoginAttempts":20}"""));
        Assert.Contains("(weaker: up to 50)", await ChangeAsync("sign-in", """{"maxLoginAttempts":50}"""), StringComparison.Ordinal);

        // Anything else: when it's something that neither alerted nor was there before.
        Assert.Contains("sign-in returnHosts (may be weaker)", await ChangeAsync("sign-in", """{"returnHosts":["a.example.com"]}"""), StringComparison.Ordinal);
        Assert.Null(await ChangeAsync("sign-in", """{"returnHosts":[]}"""));
        Assert.Null(await ChangeAsync("sign-in", """{"returnHosts":["a.example.com"]}"""));
        Assert.Contains("returnHosts", await ChangeAsync("sign-in", """{"returnHosts":["b.example.com"]}"""), StringComparison.Ordinal);

        // Another provider address asks who signs in; back to the one before is nothing new.
        static string Provider(string name) => $$"""{"enabled":true,"clientId":"homeport","discoveryUrl":"https://{{name}}.example.com/.well-known/openid-configuration"{{Flags}}}""";
        Assert.Contains("single-sign-on/generic discoveryUrl (may be weaker)", await ChangeAsync(Generic, Provider("one")), StringComparison.Ordinal);
        Assert.Contains("discoveryUrl (may be weaker)", await ChangeAsync(Generic, Provider("two")), StringComparison.Ordinal);
        Assert.Null(await ChangeAsync(Generic, Provider("one")));
        Assert.Null(await ChangeAsync(Generic, Provider("two")));
        Assert.Contains("discoveryUrl (may be weaker)", await ChangeAsync(Generic, Provider("three")), StringComparison.Ordinal);

        // What was held back, the weaker ones first.
        var later = DateTime.UtcNow + SecurityAlertThrottle.Window;
        var summary = Assert.Single(throttle.Due(later, later));
        Assert.Contains("These got or may have got weaker: sign-in maxLoginAttempts (up to 20), sign-in returnHosts, single-sign-on/generic discoveryUrl.", summary.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("#", summary.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Others", summary.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Past_the_limit_the_warning_says_so_and_the_summary_names_every_weaker_field_first()
    {
        var throttle = new SecurityAlertThrottle();
        var now = DateTime.UtcNow;
        List<SecurityAlert> Raise(params WeakerField[] fields)
        {
            var alert = new SecurityAlert(SecurityEvent.ProtectionOff, "Changed", "Changed.", now, "token")
            {
                Always = true, NameAgain = true, Subjects = [.. fields.Select(f => f.Name)], Kinds = [.. fields.Select(f => f.Name)], Weakened = [.. fields.Where(f => f.Weaker)],
                Numbers = [.. fields.Where(f => f.Level is not null)],
            };
            return throttle.TryPass(alert, now, out var extra) ? [.. extra, alert] : [.. extra];
        }

        for (var level = 1; level <= SecurityAlertThrottle.OrdinaryPlaces; level++)
        {
            Assert.StartsWith(level == SecurityAlertThrottle.OrdinaryPlaces ? "Changed. More ordinary changes like these wait" : "Changed.",
                Assert.Single(Raise(new WeakerField("sign-in rememberMeDays", true, level))).Text, StringComparison.Ordinal);
        }

        var last = Assert.Single(Raise(new WeakerField("sign-in rememberMeDays", true, 50)));
        Assert.Contains("That's the last about other sign-in settings that HomePort sends at once", last.Text, StringComparison.Ordinal);
        Assert.Contains("also when they make something weaker", last.Text, StringComparison.Ordinal);
        // The other kinds the rest of this is about have had theirs too.
        Assert.Single(Raise(new WeakerField("directory hosts", true, Now: "a", Was: "b"), new WeakerField("recovery recoveryEnabled", true, Now: "a", Was: "b"), new WeakerField("sign-in lockoutMs", true, -90000)));

        // First more ordinary ones than a summary names, then the weaker ones, one of them named as an ordinary one already.
        for (var i = 0; i < 30; i++)
        {
            Assert.Empty(Raise(new WeakerField($"directory field{i}")));
        }

        for (var i = 0; i < 30; i++)
        {
            Assert.Empty(Raise(new WeakerField($"recovery field{i}", true, Now: "a", Was: "b")));
        }

        Assert.Empty(Raise(new WeakerField("directory field0", true, Now: "a", Was: "b")));
        Assert.Empty(Raise(new WeakerField("sign-in rememberMeDays", true, 300)));
        Assert.Empty(Raise(new WeakerField("sign-in rememberMeDays", true, 200)));
        Assert.Empty(Raise(new WeakerField("sign-in lockoutMs", true, -60000)));

        var summary = Assert.Single(throttle.Due(now + SecurityAlertThrottle.Window, now + SecurityAlertThrottle.Window));
        Assert.Equal(64, summary.Count);
        Assert.Contains($" These got or may have got weaker: {string.Join(", ", Enumerable.Range(0, 30).Select(i => $"recovery field{i}"))}, directory field0, sign-in rememberMeDays (up to 300), " +
            "sign-in lockoutMs (down to 60000). Others were about directory field1, ", summary.Text, StringComparison.Ordinal);
    }

    /// <summary>What a token may change, and whether that's weaker.</summary>
    [Theory]
    [InlineData("rememberMeDays", "3", "5", "up to 5")]
    [InlineData("rememberMeDays", "5", "3", "stricter: down to 3")]
    [InlineData("lockoutMs", "300000", "60000", "down to 60000")]
    [InlineData("lockoutMs", "60000", "300000", "stricter: up to 300000")]
    [InlineData("matchUserIp", "true", "false", "")]
    [InlineData("matchUserIp", "false", "true", null)]
    [InlineData("organizrCookieForwardAuthOnly", "null", "false", "")]
    [InlineData("organizrCookieForwardAuthOnly", "false", "null", null)]
    [InlineData("returnHosts", "[\"a.example.com\"]", "[]", null)]
    [InlineData("returnHosts", "[]", "[\"a.example.com\"]", "")]
    [InlineData("resetUrl", "\"https://a.example.com\"", "\"\"", null)]
    [InlineData("resetUrl", "\"\"", "\"https://a.example.com\"", "")]
    [InlineData("title", "\"a\"", "\"b\"", null)]
    [InlineData("layout", "\"classic\"", "\"sso_first\"", null)]
    public void A_field_is_weaker_only_in_the_direction_that_protects_less(string field, string before, string after, string? weaker)
    {
        static Web.Settings.SettingsApiEndpoints.SignInArea Of(string name, string value) =>
            JsonSerializer.Deserialize<Web.Settings.SettingsApiEndpoints.SignInArea>($$"""{"{{name}}":{{value}}}""", JsonSerializerOptions.Web)!;

        var changed = TokenFields.After("sign-in", field, Of(field, before), Of(field, after), asked: false);

        Assert.Equal(weaker is null ? $"sign-in {field}" : weaker.Length == 0 ? $"sign-in {field} (may be weaker)" : $"sign-in {field} ({(weaker.StartsWith("stricter", StringComparison.Ordinal) ? weaker : "weaker: " + weaker)})", changed.Words);
        Assert.Equal(changed, WeakerField.Read(changed.Saved));
        Assert.Equal($": {changed.Words}", WeakerField.WithoutMarks($": {changed.Saved}"));
    }

    [Fact]
    public async Task Only_a_tokens_harmless_changes_wait_for_a_summary_and_each_change_is_one_alert()
    {
        var (token, id, _) = await SignInTokenAsync(high: true, AgentScopes.Read, AgentScopes.SigninWrite, AgentScopes.SecretsWrite);
        string[] changes =
        [
            """{"name":"One"}""",
            $$"""{"discoveryUrl":"https://new.example.com/.well-known/openid-configuration","clientId":"new","clientSecret":"made-up-secret"{{Flags}}}""",
            $$"""{"linkAdmins":true{{Flags}}}""",
            """{"name":"Two"}""",
        ];
        foreach (var change in changes)
        {
            using var saved = await PatchAsync(Generic, token, change, (await GetAsync(Generic, token)).ETag);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Cancel));
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var throttle = new SecurityAlertThrottle();
        var now = DateTime.UtcNow;
        var sent = new List<SecurityAlert>();
        var scan = new ScanContext(db, new SecurityAlertSettings(), new FailedSignInCounter(), alert =>
        {
            if (throttle.TryPass(alert, now, out var extra))
            {
                sent.Add(alert);
            }

            Assert.Empty(extra);
        }, new SecurityAlertState());
        var entries = await db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{id}").OrderBy(a => a.Id).ToListAsync(Cancel);
        foreach (var entry in entries)
        {
            await AuditAlerts.ClassifyAsync(scan, entry, Cancel);
        }

        Assert.Collection(sent,
            first => Assert.Contains("single-sign-on/generic name", first.Text, StringComparison.Ordinal),
            second =>
            {
                Assert.Contains("discoveryUrl", second.Text, StringComparison.Ordinal);
                Assert.Contains("clientId", second.Text, StringComparison.Ordinal);
                Assert.Contains("with a new client secret", second.Text, StringComparison.Ordinal);
                Assert.Contains("https://new.example.com/", second.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("made-up-secret", second.Text, StringComparison.Ordinal);
            },
            third => Assert.Contains("generic may link admin accounts automatically", third.Text, StringComparison.Ordinal));
        var summary = Assert.Single(throttle.Due(now + SecurityAlertThrottle.Window, now + SecurityAlertThrottle.Window));
        Assert.Equal(1, summary.Count);
        Assert.Contains("single-sign-on/generic name", summary.Text, StringComparison.Ordinal);

        // A person's goes out by itself, as before.
        var person = entries.First(entry => entry.Action == OidcAdminActions.ProviderAction);
        person.Via = null;
        sent.Clear();
        await AuditAlerts.ClassifyAsync(scan, person, Cancel);
        Assert.Single(sent);
    }

    /// <summary>Whatever isn't here alerts the first time and when it gets weaker, also a field nobody decided about.</summary>
    [Fact]
    public void Only_these_changes_by_a_token_share_an_alert()
    {
        Assert.Equal(["clientSecretExpires", "forgotUsernameText", "name", "newTab", "passwordExpiryNoticeDays", "passwordPortalName", "recoveryText", "registerText", "rememberMeDefault", "resetText", "text", "title"],
            HomePort.Web.Settings.TokenFields.Areas.Values.SelectMany(fields => fields).Select(field => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(field.Name)).Where(HomePort.Web.Settings.TokenFields.IsHarmless).Distinct().Order(StringComparer.Ordinal));
        Assert.False(HomePort.Web.Settings.TokenFields.IsHarmless("clientSecret"));
        Assert.False(HomePort.Web.Settings.TokenFields.IsHarmless("somethingNew"));
    }

    [Fact]
    public async Task A_token_without_read_hears_nothing_about_the_rest()
    {
        await SaveRawAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"name":"Private name","clientId":"homeport","discoveryUrl":"https://id.example.com"}""");
        await SaveRawAsync(OidcSettings.Section, """{"enabled":true,"groupMappingMode":"lowest_privilege","groupMappings":{"private-owners":0,"friends":4}}""");
        var (reader, _, _) = await SignInTokenAsync(high: false);
        var (writer, _, _) = await SignInTokenAsync(high: true, AgentScopes.SigninWrite);

        using var rights = await PatchAsync(Sso, writer, """{"groupMappingMode":"highest_privilege"}""", (await GetAsync(Sso, reader)).ETag);
        Assert.DoesNotContain("private", (await AssertRefusedAsync(rights, HttpStatusCode.Conflict, "signin.gives-admin-rights")).ToString(), StringComparison.OrdinalIgnoreCase);
        using var who = await PatchAsync(Generic, writer, """{"clientId":"other"}""", (await GetAsync(Generic, reader)).ETag);
        Assert.DoesNotContain("private", (await AssertRefusedAsync(who, HttpStatusCode.Conflict, "signin.changes-who-signs-in")).ToString(), StringComparison.OrdinalIgnoreCase);
        using var secret = await PatchAsync(Generic, writer, """{"clientSecret":"made-up"}""", (await GetAsync(Generic, reader)).ETag);
        await AssertRefusedAsync(secret, HttpStatusCode.Forbidden, "auth.scope");
    }

    [Fact]
    public async Task An_address_with_a_login_in_it_is_shown_without_and_kept()
    {
        await SaveRawAsync("signin", """{"resetUrl":"https://alex:private@reset.example.com/a","registerUrl":"https://example.com/@join"}""");
        var (token, _, _) = await SignInTokenAsync(high: false);
        var (view, etag) = await GetAsync("sign-in", token);
        Assert.Equal(("https://reset.example.com/a", "https://example.com/@join"), (view.GetProperty("resetUrl").GetString(), view.GetProperty("registerUrl").GetString()));

        using var saved = await PatchAsync("sign-in", token, """{"title":"Hello","resetUrl":"https://reset.example.com/a"}""", etag);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Contains("alex:private@", await RawAsync("signin"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_person_confirms_the_same_changes_as_on_the_page()
    {
        await ConfirmSettingsAsync(Confirmed.EveryTime());
        using var client = await PersonAsync();
        Task<(HttpStatusCode Status, string? Code)> SendAsync(string area, string body) => SendAsPersonAsync(client, area, body);

        foreach (var (area, body) in new[]
        {
            ("sign-in", """{"maxLoginAttempts":9}"""), ("directory", """{"baseDn":"dc=example,dc=com"}"""), ("directory-groups", """{"enabled":true,"mappings":{"Staff":1},"giveAdminRights":true}"""),
            (Sso, """{"autoCreateUsers":false}"""), (Generic, """{"name":"Id"}"""), ("recovery", """{"registration":"open"}"""),
        })
        {
            Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), await SendAsync(area, body));
            Assert.Equal((HttpStatusCode.OK, null), await SendAsync(area, body[..^1] + $$""","currentPassword":"{{Password}}"}"""));
        }

        // What nobody is asked for on the page either, and no entry about a token.
        Assert.Equal((HttpStatusCode.OK, null), await SendAsync("sign-in", """{"title":"Hello"}"""));
        Assert.Empty(await _factory.AuditAsync(SignInChanges.ByTokenAction));
    }

    [Fact]
    public async Task A_person_is_asked_once_in_the_settings_hours_for_all_sign_in_areas()
    {
        using var client = await PersonAsync();
        Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), await SendAsPersonAsync(client, Sso, """{"autoCreateUsers":false}"""));
        Assert.Equal((HttpStatusCode.OK, null), await SendAsPersonAsync(client, Sso, $$"""{"autoCreateUsers":false,"currentPassword":"{{Password}}"}"""));
        Assert.Equal((HttpStatusCode.OK, null), await SendAsPersonAsync(client, "sign-in", """{"maxLoginAttempts":9}"""));
        Assert.Equal((HttpStatusCode.OK, null), await SendAsPersonAsync(client, Generic, """{"name":"Id"}"""));
    }

    [Fact]
    public async Task Not_asking_people_changes_nothing_for_tokens_or_the_two_flags()
    {
        var settings = new StepUpSettings();
        foreach (var group in Enum.GetValues<ConfirmGroup>())
        {
            settings.Choose(group, ConfirmChoice.Never);
        }

        await ConfirmSettingsAsync(settings);
        using var client = await PersonAsync();
        Assert.Equal((HttpStatusCode.OK, null), await SendAsPersonAsync(client, "sign-in", """{"maxLoginAttempts":9}"""));
        Assert.Equal((HttpStatusCode.Conflict, "signin.gives-admin-rights"), await SendAsPersonAsync(client, "directory-groups", """{"enabled":true,"mappings":{"Staff":1}}"""));
        Assert.Equal((HttpStatusCode.Conflict, "signin.changes-who-signs-in"),
            await SendAsPersonAsync(client, Generic, """{"enabled":true,"discoveryUrl":"https://id.example.com","clientId":"home","clientSecret":"made-up"}"""));

        // A token has nobody to ask, so neither the setting nor a password it sends stands in for admin:high.
        var (token, _, _) = await SignInTokenAsync(high: false);
        foreach (var body in new[] { """{"maxLoginAttempts":8}""", $$"""{"maxLoginAttempts":8,"currentPassword":"{{Password}}"}""" })
        {
            using var refused = await PatchAsync("sign-in", token, body, (await GetAsync("sign-in", token)).ETag);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        // And signin:write is still only for somebody with a second step.
        var without = await _factory.AddUserAsync("no-second-step", GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var (created, error) = await Confirmed.TokenAsync(scope.ServiceProvider, without, "script", 1, SignInScopes, Cancel);
        Assert.Null(created);
        Assert.Equal("token.signin-needs-2fa", error?.Code);
    }

    [Fact]
    public async Task How_HomePort_confirms_its_you_cant_be_changed_here()
    {
        await ConfirmSettingsAsync(Confirmed.EveryTime());
        var before = await RawAsync(StepUpSettings.Section);
        var (token, _, _) = await SignInTokenAsync(high: true);
        foreach (var field in typeof(StepUpSettings).GetProperties().Where(p => p.CanWrite).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)))
        {
            foreach (var area in new[] { "sign-in", "directory", "directory-groups", Sso, Generic, "recovery" })
            {
                var (view, etag) = await GetAsync(area, token);
                Assert.False(view.TryGetProperty(field, out _), $"{area} {field}");
                using var refused = await PatchAsync(area, token, $$"""{"{{field}}":null}""", etag);
                Assert.False(refused.IsSuccessStatusCode, $"{area} {field}");
            }
        }

        foreach (var area in new[] { StepUpSettings.Section, "confirm" })
        {
            using var none = await PatchAsync(area, token, """{"ask":false}""", "\"x\"");
            Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        }

        Assert.Equal(before, await RawAsync(StepUpSettings.Section));
    }

    private const string Password = "correct horse battery";

    private Task ConfirmSettingsAsync(StepUpSettings settings) =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, settings, Cancel));

    /// <summary>A signed-in Admin with a password and no second step.</summary>
    private async Task<HttpClient> PersonAsync()
    {
        var user = await _factory.AddUserAsync("sign-in-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            var saved = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
            saved.PasswordHash = LocalPasswords.Hash(saved, Password);
            await db.SaveChangesAsync(Cancel);
        });
        return await _factory.SignedInClientAsync(user);
    }

    private static async Task<(HttpStatusCode Status, string? Code)> SendAsPersonAsync(HttpClient client, string area, string body)
    {
        using var read = await client.GetAsync(Url(area), Cancel);
        using var request = new HttpRequestMessage(HttpMethod.Patch, Url(area)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.ToString());
        await AntiforgeryAsync(client, request);
        using var response = await client.SendAsync(request, Cancel);
        return (response.StatusCode, (await ReadAsync(response)).TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    private static async Task<JsonElement> AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var problem = await ReadAsync(response);
        Assert.Equal((status, code), (response.StatusCode, problem.GetProperty("code").GetString()));
        return problem;
    }

    /// <summary>A script's token as the API tokens page makes one: its Admin has two-factor sign-in.</summary>
    private async Task<(string Token, int Id, User Owner)> SignInTokenAsync(bool high, params string[] scopes)
    {
        var owner = await _factory.AddUserAsync("sign-in-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(owner.Id), Totp.NewSecret(), Cancel);
        }

        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = "sign-in script", Kind = ApiToken.KindScript, TokenHash = ApiToken.HashOf(token),
            Scopes = ApiTokenScopes.Format([.. scopes.Length > 0 ? scopes : SignInScopes, .. high ? new[] { AgentScopes.AdminHigh } : []]),
            UserId = owner.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
        };
        await _factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return (token, row.Id, owner);
    }
}
