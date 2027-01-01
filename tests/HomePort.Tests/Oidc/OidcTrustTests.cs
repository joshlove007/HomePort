using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Oidc;

/// <summary>What HomePort believes from a provider: which names and emails may link existing accounts, and over what.</summary>
public sealed class OidcTrustTests : IDisposable
{
    // What a provider set up by the tests has.
    private static readonly string Connection = OidcConnection.IdOf(new OidcProviderSettings());

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task The_display_name_never_links_an_account()
    {
        await _test.ConfigureAsync();
        var alice = await _test.AddUserAsync("alice", GroupLevels.User);
        _test.Idp.Claims = new() { ["sub"] = "sub-x", ["name"] = "alice", ["email"] = "x@example.test" };

        using var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var created = Assert.Single(_test.SignIns).User;
        Assert.NotEqual(alice.Id, created.Id);
        Assert.Equal("x@example.test", created.Username);
    }

    [Fact]
    public async Task Synology_trusts_its_username_claim_only()
    {
        await _test.ConfigureAsync("synology");
        var erin = await _test.AddUserAsync("erin", GroupLevels.User);
        _test.Idp.Claims = new() { ["sub"] = "syno-1", ["preferred_username"] = "erin" };

        Assert.Contains("account with your username already exists", await FailedAsync("synology"), StringComparison.Ordinal);

        _test.Idp.Claims = new() { ["sub"] = "syno-2", ["username"] = "erin" };
        using var response = await SignInAsync("synology");
        Assert.Equal(erin.Id, Assert.Single(_test.SignIns).User.Id);
    }

    [Fact]
    public async Task Generic_providers_link_by_name_or_unverified_email_only_when_trusted()
    {
        await _test.ConfigureAsync("generic");
        var alice = await _test.AddUserAsync("alice", GroupLevels.User);
        var bob = await _test.AddUserAsync("bob.local", GroupLevels.User, "bob@example.test");

        Assert.Contains("account with your username already exists", await FailedAsync("generic"), StringComparison.Ordinal);
        _test.Idp.Claims = new() { ["sub"] = "sub-bob-1", ["preferred_username"] = "bobby", ["email"] = "bob@example.test" };
        using (var untrusted = await SignInAsync("generic"))
        {
            Assert.NotEqual(bob.Id, _test.SignIns[^1].User.Id);
        }

        await ForgetLastSignInAsync();

        await _test.ConfigureAsync("generic", provider: p => p.TrustUsernames = true);
        _test.Idp.Claims = FakeIdp.Person("sub-alice-2", "alice", null);
        using (var byName = await SignInAsync("generic"))
        {
            Assert.Equal(alice.Id, _test.SignIns[^1].User.Id);
        }

        _test.Idp.Claims = new() { ["sub"] = "sub-bob-2", ["preferred_username"] = "bobby2", ["email"] = "bob@example.test" };
        using var byEmail = await SignInAsync("generic");
        Assert.Equal(bob.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task Email_links_only_when_the_provider_says_it_is_verified()
    {
        await _test.ConfigureAsync();
        var local = await _test.AddUserAsync("alice.local", GroupLevels.User, "alice@example.test");

        _test.Idp.Claims = new() { ["sub"] = "sub-1", ["preferred_username"] = "alice2", ["email"] = "alice@example.test" };
        using (var unverified = await SignInAsync())
        {
            Assert.NotEqual(local.Id, _test.SignIns[^1].User.Id);
        }

        await ForgetLastSignInAsync();

        _test.Idp.Claims = new() { ["sub"] = "sub-2", ["preferred_username"] = "alice3", ["email"] = "alice@example.test", ["email_verified"] = false };
        using (var refused = await SignInAsync())
        {
            Assert.NotEqual(local.Id, _test.SignIns[^1].User.Id);
        }

        await ForgetLastSignInAsync();

        _test.Idp.Claims = new() { ["sub"] = "sub-3", ["preferred_username"] = "alice4", ["email"] = "alice@example.test", ["email_verified"] = true };
        using var verified = await SignInAsync();
        Assert.Equal(local.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task Entra_trusts_the_upn_of_members_of_the_configured_tenant_only()
    {
        const string Tenant = "7a3c0d55-0000-4000-8000-000000000001";
        _test.Idp.TokenIssuer = $"{FakeIdp.Issuer}/{Tenant}/v2.0";
        await _test.ConfigureAsync("entra", provider: p => p.TenantId = Tenant);
        var dana = await _test.AddUserAsync("dana@example.test", GroupLevels.User);
        await _test.AddUserAsync("gus@example.test", GroupLevels.User);
        await _test.AddUserAsync("other@example.test", GroupLevels.User);

        _test.Idp.Claims = new() { ["sub"] = "s1", ["oid"] = "o-dana", ["tid"] = Tenant, ["preferred_username"] = "dana@example.test" };
        using (var member = await SignInAsync("entra"))
        {
            Assert.Equal(dana.Id, Assert.Single(_test.SignIns).User.Id);
        }

        // A guest signed in by their own home tenant, and a token from another tenant, aren't trusted.
        _test.Idp.Claims = new() { ["sub"] = "s2", ["oid"] = "o-gus", ["tid"] = Tenant, ["preferred_username"] = "gus@example.test", ["idp"] = "https://sts.windows.net/another-tenant/" };
        Assert.Contains("account with your username already exists", await FailedAsync("entra"), StringComparison.Ordinal);
        _test.Idp.Claims = new() { ["sub"] = "s3", ["oid"] = "o-other", ["tid"] = "11111111-0000-4000-8000-000000000002", ["preferred_username"] = "other@example.test" };
        Assert.Contains("account with your username already exists", await FailedAsync("entra"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_another_provider_created_is_never_linked_automatically()
    {
        // An attacker signs in through a generic provider that doesn't verify emails, claiming the victim's address
        // and UPN; HomePort creates that account.
        await _test.ConfigureAsync("generic");
        _test.Idp.Claims = new() { ["sub"] = "attacker", ["preferred_username"] = "victim@example.test", ["email"] = "victim@example.test" };
        using (var created = await SignInAsync("generic"))
        {
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        }

        var planted = _test.SignIns[^1].User;
        Assert.Equal("oidc", planted.AuthSource);

        // The victim's Google sign-in with that address verified doesn't land in the planted account (and can't take
        // its name for a new one either).
        await _test.ConfigureAsync("google");
        _test.Idp.Claims = new() { ["sub"] = "google-victim", ["email"] = "victim@example.test", ["email_verified"] = true, ["name"] = "Victim" };
        Assert.Contains("already exists", await FailedAsync("google"), StringComparison.Ordinal);

        // Nor does their Entra sign-in, whose UPN HomePort trusts and which matches the planted username.
        const string Tenant = "7a3c0d55-0000-4000-8000-000000000001";
        _test.Idp.TokenIssuer = $"{FakeIdp.Issuer}/{Tenant}/v2.0";
        await _test.ConfigureAsync("entra", provider: p =>
        {
            p.TenantId = Tenant;
            p.DiscoveryUrl = FakeIdp.DiscoveryUrl + "?tenant";
        });
        _test.Idp.Claims = new() { ["sub"] = "s", ["oid"] = "o-victim", ["tid"] = Tenant, ["preferred_username"] = "victim@example.test" };
        Assert.Contains("weren&#x27;t confirmed by the directory, an import or an admin", await FailedAsync("entra"), StringComparison.Ordinal);
        Assert.Equal(1, await _test.WithDbAsync(db => db.ExternalLogins.CountAsync(l => l.UserId == planted.Id, Ct)));
    }

    [Fact]
    public async Task Addresses_on_accounts_sso_created_never_count_for_email_matching()
    {
        var victim = await _test.AddUserAsync("victim.local", GroupLevels.User, "victim@example.test");
        await _test.ConfigureAsync("generic");
        _test.Idp.Claims = new() { ["sub"] = "attacker", ["preferred_username"] = "attacker", ["email"] = "victim@example.test" };
        using (var planted = await SignInAsync("generic"))
        {
            Assert.NotEqual(victim.Id, _test.SignIns[^1].User.Id);
        }

        // Only the victim's own account has the address as far as linking is concerned, so their verified sign-in finds it.
        await _test.ConfigureAsync("google");
        _test.Idp.Claims = new() { ["sub"] = "google-victim", ["email"] = "victim@example.test", ["email_verified"] = true };
        using var google = await SignInAsync("google");
        Assert.Equal(victim.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task Only_accounts_from_the_directory_or_an_import_link_automatically()
    {
        await _test.ConfigureAsync();
        var planted = await _test.AddUserAsync("planted", GroupLevels.User, "victim@example.test", u => (u.AuthSource, u.IdentifiersTrusted) = ("local", false));
        var eve = await _test.AddUserAsync("eve", GroupLevels.User, change: u => (u.AuthSource, u.IdentifiersTrusted) = ("local", false));
        var directory = await _test.AddUserAsync("dir", GroupLevels.User, change: u => (u.AuthSource, u.IdentifiersTrusted) = ("ldap", true));

        // A local account that typed in the victim's address isn't where the victim's verified sign-in lands.
        _test.Idp.Claims = new() { ["sub"] = "sub-victim", ["preferred_username"] = "victim", ["email"] = "victim@example.test", ["email_verified"] = true };
        using (var victim = await SignInAsync())
        {
            Assert.NotEqual(planted.Id, _test.SignIns[^1].User.Id);
        }

        _test.Idp.Claims = new() { ["sub"] = "sub-eve", ["preferred_username"] = "eve" };
        Assert.Contains("weren&#x27;t confirmed by the directory, an import or an admin", await FailedAsync("keycloak"), StringComparison.Ordinal);

        _test.Idp.Claims = new() { ["sub"] = "sub-dir", ["preferred_username"] = "dir" };
        using var linked = await SignInAsync();
        Assert.Equal(directory.Id, _test.SignIns[^1].User.Id);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.UserId == planted.Id || l.UserId == eve.Id, Ct)));
    }

    [Fact]
    public async Task Editing_your_own_username_or_email_ends_automatic_linking()
    {
        await _test.ConfigureAsync();
        var self = await _test.AddUserAsync("imp", GroupLevels.User, "imp@example.test");
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == self.Id).ExecuteUpdateAsync(
            u => u.SetProperty(x => x.PasswordHash, new PasswordHasher<User>().HashPassword(self, "Imp-pass-1")), Ct));
        var other = await _test.AddUserAsync("other", GroupLevels.User, "other@example.test");
        using (var selfClient = await _test.SignedInClientAsync(self))
        {
            (await CompatCalls.PutAsync(selfClient, $"/api/v2/users/{self.Id}", new { email = "imp2@example.test", current_password = "Imp-pass-1" })).AssertSuccess("User info updated");
        }

        using (var adminClient = await _test.SignedInClientAsync(await _test.AddUserAsync("root", GroupLevels.Admin)))
        {
            (await CompatCalls.PutAsync(adminClient, $"/api/v2/users/{other.Id}", new { email = "other2@example.test" })).AssertSuccess("User info updated");
        }

        // Where the accounts came from doesn't change; only whether their identifiers are trusted does.
        var selfAfter = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == self.Id, Ct));
        var otherAfter = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == other.Id, Ct));
        Assert.Equal(("import", false), (selfAfter.AuthSource, selfAfter.IdentifiersTrusted));
        Assert.Equal(("import", true), (otherAfter.AuthSource, otherAfter.IdentifiersTrusted));

        _test.Idp.Claims = new() { ["sub"] = "sub-imp", ["preferred_username"] = "imp" };
        Assert.Contains("weren&#x27;t confirmed by the directory, an import or an admin", await FailedAsync("keycloak"), StringComparison.Ordinal);
        _test.Idp.Claims = new() { ["sub"] = "sub-other", ["preferred_username"] = "other" };
        using var linked = await SignInAsync();
        Assert.Equal(other.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task Sending_back_your_own_unchanged_username_and_email_keeps_automatic_linking()
    {
        await _test.ConfigureAsync();
        var self = await _test.AddUserAsync("imp", GroupLevels.User, "imp@example.test");
        using (var selfClient = await _test.SignedInClientAsync(self))
        {
            (await CompatCalls.PutAsync(selfClient, $"/api/v2/users/{self.Id}", new { username = " imp ", email = "imp@example.test" })).AssertSuccess("User info updated");
        }

        Assert.True((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == self.Id, Ct))).IdentifiersTrusted);
        _test.Idp.Claims = new() { ["sub"] = "sub-imp", ["preferred_username"] = "imp" };
        using var linked = await SignInAsync();
        Assert.Equal(self.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task The_importers_provenance_record_is_not_a_single_sign_on_link()
    {
        await _test.ConfigureAsync();
        var imported = await _test.AddUserAsync("imp", GroupLevels.User, "imp@example.test");
        var coAdmin = await _test.AddUserAsync("co-imp", GroupLevels.CoAdmin);
        var provenance = await _test.WithDbAsync(async db =>
        {
            ExternalLogin Record(User user, string organizrId) => new()
            {
                Provider = HomePort.Import.OrganizrImport.ImportProvenanceProvider,
                Issuer = "11111111-2222-3333-4444-555555555555",
                Subject = organizrId,
                UserId = user.Id,
                Linked = DateTime.UtcNow,
            };
            var mine = Record(coAdmin, "8");
            db.ExternalLogins.AddRange(Record(imported, "7"), mine);
            await db.SaveChangesAsync(Ct);
            return mine.Id;
        });

        // An imported account with its import record still gets its first single sign-on link automatically.
        _test.Idp.Claims = new() { ["sub"] = "sub-imp", ["preferred_username"] = "imp" };
        using (var linked = await SignInAsync())
        {
            Assert.Equal(imported.Id, _test.SignIns[^1].User.Id);
        }

        // It isn't listed among someone's linked sign-ins, and can't be removed there, not even by an Admin.
        using (var page = await _test.SignedInClientAsync(coAdmin))
        {
            var html = await page.GetStringAsync(new Uri("/admin/oidc", UriKind.Relative), Ct);
            Assert.Contains("None yet", html, StringComparison.Ordinal);
            Assert.DoesNotContain("organizr-import", html, StringComparison.Ordinal);
        }

        var admin = await _test.AddUserAsync("root", GroupLevels.Admin);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        foreach (var caller in new[] { coAdmin, admin })
        {
            var sessionId = Guid.NewGuid().ToString("N");
            db.Sessions.Add(new Session { Id = sessionId, UserId = caller.Id, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1) });
            await db.SaveChangesAsync(Ct);
            var current = new CurrentUser(caller.Id, caller.Username, caller.GroupId, sessionId);
            Assert.Equal(OidcAdminActions.NotSsoLink, await OidcAdminActions.RemoveLinkAsync(_test.Scopes, current, provenance, Ct));
        }

        Assert.True(await db.ExternalLogins.AnyAsync(l => l.Id == provenance, Ct));
    }

    [Fact]
    public async Task Identifier_changes_are_judged_the_way_the_database_compares_names()
    {
        await _test.ConfigureAsync();
        var asciiCase = await _test.AddUserAsync("Imp", GroupLevels.User);
        var umlautCase = await _test.AddUserAsync("Änne", GroupLevels.User);

        // ASCII case is the same name to the database; a non-ASCII letter's case makes another name (so, renaming yourself,
        // it takes the password).
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == umlautCase.Id).ExecuteUpdateAsync(
            u => u.SetProperty(x => x.PasswordHash, new PasswordHasher<User>().HashPassword(umlautCase, "Aenne-pass-1")), Ct));
        foreach (var (user, newName) in new[] { (asciiCase, "IMP"), (umlautCase, "änne") })
        {
            using var client = await _test.SignedInClientAsync(user);
            (await CompatCalls.PutAsync(client, $"/api/v2/users/{user.Id}", new { username = newName, current_password = "Aenne-pass-1" })).AssertSuccess("User info updated");
        }

        Assert.True((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == asciiCase.Id, Ct))).IdentifiersTrusted);
        Assert.False((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == umlautCase.Id, Ct))).IdentifiersTrusted);
    }

    [Fact]
    public async Task A_different_userinfo_email_does_not_inherit_the_id_tokens_verification()
    {
        await _test.ConfigureAsync();
        var other = await _test.AddUserAsync("other.local", GroupLevels.User, "other@example.test");

        _test.Idp.Claims = new() { ["sub"] = "sub-1", ["preferred_username"] = "newbie", ["email"] = "me@example.test", ["email_verified"] = true };
        _test.Idp.UserInfo = new() { ["sub"] = "sub-1", ["email"] = "other@example.test" };
        using (var inherited = await SignInAsync())
        {
            Assert.NotEqual(other.Id, _test.SignIns[^1].User.Id);
        }

        _test.Idp.Claims = new() { ["sub"] = "sub-2", ["preferred_username"] = "newbie2", ["email"] = "me@example.test", ["email_verified"] = true };
        _test.Idp.UserInfo = new() { ["sub"] = "sub-2", ["email"] = "other@example.test", ["email_verified"] = true };
        using var own = await SignInAsync();
        Assert.Equal(other.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task Userinfo_email_verified_without_an_email_does_not_verify_the_id_tokens()
    {
        await _test.ConfigureAsync();
        var local = await _test.AddUserAsync("alice.local", GroupLevels.User, "alice@example.test");
        _test.Idp.Claims = new() { ["sub"] = "sub-1", ["preferred_username"] = "alice2", ["email"] = "alice@example.test", ["email_verified"] = false };
        _test.Idp.UserInfo = new() { ["sub"] = "sub-1", ["email_verified"] = true };

        using var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotEqual(local.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task Email_verified_never_vouches_for_an_email_shaped_username()
    {
        await _test.ConfigureAsync();
        var bob = await _test.AddUserAsync("bob.local", GroupLevels.User, "bob@example.test");
        _test.Idp.Claims = new() { ["sub"] = "sub-bob", ["preferred_username"] = "bob@example.test", ["email_verified"] = true };
        var signIns = _test.SignIns.Count;

        using var response = await SignInAsync();

        // Not linked to bob, and no new account named after his address either (typed at the password sign-in, that
        // name would find the new account instead of his).
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("email address of another HomePort account", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(signIns, _test.SignIns.Count);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Username == "bob@example.test", TestContext.Current.CancellationToken)));
        Assert.Equal(bob.Id, (await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Email == "bob@example.test", TestContext.Current.CancellationToken))).Id);
    }

    [Fact]
    public async Task An_authorized_party_must_be_homeport()
    {
        await _test.ConfigureAsync();

        _test.Idp.Claims["azp"] = "someone-else";
        Assert.Contains("different application", await FailedAsync("keycloak"), StringComparison.Ordinal);

        _test.Idp.Claims.Remove("azp");
        _test.Idp.Audience = new[] { FakeIdp.ClientId, "another-api" };
        Assert.Contains("different application", await FailedAsync("keycloak"), StringComparison.Ordinal);

        _test.Idp.Claims["azp"] = FakeIdp.ClientId;
        using var response = await SignInAsync();
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Theory]
    [InlineData("https://idp.example/.well-known/openid-configuration", true)]
    [InlineData("http://localhost:9000/.well-known/openid-configuration", true)]
    [InlineData("http://127.0.0.1/x", true)]
    [InlineData("http://[::1]/x", true)]
    [InlineData("http://idp.example/.well-known/openid-configuration", false)]
    [InlineData("http://192.168.1.10/x", false)]
    [InlineData("ftp://idp.example/x", false)]
    [InlineData("/relative", false)]
    public void Only_https_or_loopback_http_is_accepted(string url, bool secure) =>
        Assert.Equal(secure, OidcHttp.IsSecureUrl(url));

    [Fact]
    public async Task Plain_http_discovery_or_endpoints_are_refused_with_a_reason()
    {
        using var admin = await _test.SignedInClientAsync(await _test.AddUserAsync("root", GroupLevels.Admin));

        await _test.ConfigureAsync(provider: p => p.DiscoveryUrl = "http://idp.example/.well-known/openid-configuration");
        using (var plainUrl = await admin.GetAsync(new Uri("/api/v2/oidc/keycloak/test", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, plainUrl.StatusCode);
            Assert.Contains("must be an https address", await plainUrl.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        await _test.ConfigureAsync();
        _test.Idp.PlainHttpTokenEndpoint = true;
        using (var plainEndpoint = await admin.GetAsync(new Uri("/api/v2/oidc/keycloak/test", UriKind.Relative), Ct))
        {
            Assert.Contains("token_endpoint must be an https address", await plainEndpoint.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using var anonymous = _test.Client();
        using var authorize = await anonymous.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, authorize.StatusCode);
    }

    [Fact]
    public async Task Loopback_http_discovery_works_for_local_testing()
    {
        await _test.ConfigureAsync(provider: p => p.DiscoveryUrl = "http://localhost/.well-known/openid-configuration");

        using var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task A_new_account_is_made_only_as_its_sign_in_judged_it()
    {
        await _test.ConfigureAsync();
        var identity = new OidcIdentity(FakeIdp.Issuer, "sub-newbie", "newbie", null, null, []);
        var settings = new OidcSettings();
        var now = DateTime.UtcNow;

        var (found, planned) = await _test.WithDbAsync(async db => (
            await OidcAccounts.FindOrLinkAsync(db, settings, "keycloak", Connection, "Keycloak", identity, null, false, false, now, NullLogger.Instance, Ct),
            await OidcAccounts.NewAccountAsync(db, settings, "Keycloak", identity, null, now, Ct)));
        Assert.Null(found);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Username == "newbie", Ct)));

        // Judged for another group than it would get now: nothing is made.
        await Assert.ThrowsAsync<OidcSignInException>(() => _test.WithDbAsync(db =>
            OidcAccounts.CreateAsync(db, settings, "keycloak", Connection, "Keycloak", identity, null, new User { Username = planned.Username, GroupId = GroupLevels.Admin }, now, () => false, Ct)));
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Username == "newbie", Ct)));

        // The provider logged this sign-in out meanwhile: nothing is made either.
        await Assert.ThrowsAsync<OidcSignInException>(() => _test.WithDbAsync(db =>
            OidcAccounts.CreateAsync(db, settings, "keycloak", Connection, "Keycloak", identity, null, planned, now, () => true, Ct)));
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Username == "newbie", Ct)));

        var made = await _test.WithDbAsync(db => OidcAccounts.CreateAsync(db, settings, "keycloak", Connection, "Keycloak", identity, null, planned, now, () => false, Ct));
        Assert.Equal((planned.Username, planned.GroupId), (made.Username, made.GroupId));

        // A second sign-in of the same person judged at the same time as a new account: it never lands on the one just made.
        var error = await Assert.ThrowsAsync<OidcSignInException>(() => _test.WithDbAsync(db =>
            OidcAccounts.CreateAsync(db, settings, "keycloak", Connection, "Keycloak", identity, null, planned, now, () => false, Ct)));
        Assert.Contains("Please try again", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, await _test.WithDbAsync(db => db.Users.CountAsync(u => u.Username == "newbie", Ct)));
        Assert.Equal(1, await _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == "user.create" && a.UserId == made.Id, Ct)));
    }

    [Fact]
    public async Task Linking_holds_the_write_lock_from_its_checks_to_its_insert()
    {
        await _test.ConfigureAsync();
        var carol = await _test.AddUserAsync("carol", GroupLevels.User);
        var identity = new OidcIdentity(FakeIdp.Issuer, "sub-carol", "carol", null, null, [], TrustedUsername: "carol");
        SqliteException? competitor = null;

        // A second sign-in tries to link the account while this one is between its checks and its save: it has to wait
        // (and here gives up after a second) instead of slipping in.
        await using (var db = DbWithInterceptor(async _ =>
        {
            await using var other = new SqliteConnection($"Data Source={_test.DatabasePath};Default Timeout=1;Pooling=False");
            await other.OpenAsync(Ct);
            await using var insert = other.CreateCommand();
            insert.CommandText = "INSERT INTO ExternalLogins (Provider, Issuer, Subject, UserId, Linked) VALUES ('synology', 'https://nas.test', 'winner', $user, '2027-01-01 00:00:00')";
            insert.Parameters.AddWithValue("$user", carol.Id);
            competitor = await Assert.ThrowsAsync<SqliteException>(() => insert.ExecuteNonQueryAsync(Ct));
        }))
        {
            var user = await OidcAccounts.FindOrLinkAsync(db, new OidcSettings(), "keycloak", Connection, "Keycloak", identity, null, false, false, DateTime.UtcNow, NullLogger.Instance, Ct);
            Assert.Equal(carol.Id, user!.Id);
        }

        Assert.Equal(5, competitor!.SqliteErrorCode); // SQLITE_BUSY
        Assert.Equal(["keycloak"], await _test.WithDbAsync(db => db.ExternalLogins.Where(l => l.UserId == carol.Id).Select(l => l.Provider).ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_link_the_unique_indexes_refuse_fails_readably()
    {
        await _test.ConfigureAsync();
        var carol = await _test.AddUserAsync("carol", GroupLevels.User);
        var dave = await _test.AddUserAsync("dave", GroupLevels.User);
        var identity = new OidcIdentity(FakeIdp.Issuer, "sub-carol", "carol", null, null, [], TrustedUsername: "carol");

        // A competing link appears right before the save (inside the same transaction, which only the database's unique
        // (user, provider) index can then catch).
        await using (var db = DbWithInterceptor(context => InsertCompetingLinkAsync(context, carol.Id)))
        {
            var error = await Assert.ThrowsAsync<OidcSignInException>(() =>
                OidcAccounts.FindOrLinkAsync(db, new OidcSettings(), "keycloak", Connection, "Keycloak", identity, null, false, false, DateTime.UtcNow, NullLogger.Instance, Ct));
            Assert.Contains("already linked to a different Keycloak identity", error.Message, StringComparison.Ordinal);
        }

        using var daves = await _test.SignedInClientAsync(dave);
        var session = await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == dave.Id).Select(s => s.Id).SingleAsync(Ct));
        await using (var db = DbWithInterceptor(context => InsertCompetingLinkAsync(context, dave.Id)))
        {
            var error = await Assert.ThrowsAsync<OidcSignInException>(() =>
                OidcAccounts.LinkToAsync(db, "keycloak", Connection, "Keycloak", identity with { Subject = "sub-dave" }, dave.Id, session, dave.SecurityStamp, DateTime.UtcNow, Ct));
            Assert.Contains("already linked to a different Keycloak identity", error.Message, StringComparison.Ordinal);
        }

        // Both attempts rolled back, competing rows included.
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
    }

    private static Task<int> InsertCompetingLinkAsync(DbContext context, int userId) =>
        context.Database.ExecuteSqlAsync(
            $"INSERT INTO ExternalLogins (Provider, Issuer, Subject, UserId, Linked, IdentifiersVouched) VALUES ('keycloak', {FakeIdp.Issuer}, {"winner-" + userId}, {userId}, '2027-01-01 00:00:00', 0)", Ct);

    private HomePortDb DbWithInterceptor(Func<DbContext, Task> beforeFirstSave) =>
        new(new DbContextOptionsBuilder<HomePortDb>()
            .UseSqlite($"Data Source={_test.DatabasePath};Pooling=False")
            .AddInterceptors(new BeforeFirstSaveInterceptor(beforeFirstSave))
            .Options);
    /// <summary>Deletes the account the last sign-in created, so its copy of a shared email doesn't make the next match ambiguous.</summary>
    private Task<int> ForgetLastSignInAsync()
    {
        var id = _test.SignIns[^1].User.Id;
        return _test.WithDbAsync(db => db.Users.Where(u => u.Id == id).ExecuteDeleteAsync(Ct));
    }

    private async Task<HttpResponseMessage> SignInAsync(string providerId = "keycloak")
    {
        using var client = _test.Client();
        return await _test.SignInAsync(client, providerId);
    }

    private async Task<string> FailedAsync(string providerId)
    {
        using var response = await SignInAsync(providerId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    /// <summary>Runs something the first time the context saves, between HomePort's checks and its insert.</summary>
    private sealed class BeforeFirstSaveInterceptor(Func<DbContext, Task> action) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await action(eventData.Context!);
            }

            return result;
        }
    }
}
