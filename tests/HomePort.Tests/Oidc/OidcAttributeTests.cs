using System.Net;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

public sealed class OidcAttributeTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Each_sign_in_copies_the_mapped_claims_and_unverified_addresses_are_left_alone()
    {
        await _test.ConfigureAsync(provider: p => p.Attributes.OtherEmails = ["alt_mails"]);
        _test.Idp.Claims = Person("Kay Cee", "kc@example.test", verified: true);

        await SignInAsync();
        var first = await UserAsync("kc-user");
        _test.Idp.Claims = Person("Kay C. Renamed", "kc.unverified@example.test", verified: false);
        await SignInAsync();
        var second = await UserAsync("kc-user");

        Assert.Equal(("Kay Cee", "kc-user", "kc@example.test", "kay.alt@example.test"), (first.DisplayName, first.PrincipalName, first.Email, first.OtherEmails));
        Assert.Equal("Kay C. Renamed", second.DisplayName);
        Assert.Equal("kc@example.test", second.Email);
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.UserId == first.Id && a.Action == "user.attributes" && a.Detail!.Contains("from Keycloak"), Ct)));
    }

    [Fact]
    public async Task A_provider_that_doesnt_vouch_for_names_only_gives_the_display_name()
    {
        await _test.ConfigureAsync("generic");
        _test.Idp.Claims = Person("Gen One", "gen@example.test", verified: true);
        await SignInAsync("generic");
        _test.Idp.Claims = Person("Gen Two", "gen.changed@example.test", verified: true);

        await SignInAsync("generic");

        var user = await UserAsync("kc-user");
        Assert.Equal(("Gen Two", null, "gen@example.test"), (user.DisplayName, user.PrincipalName, user.Email));
    }

    [Fact]
    public async Task A_mapped_short_name_claim_names_new_accounts_and_admins_claims_are_kept_for_the_preview()
    {
        await _test.ConfigureAsync(provider: p => p.Attributes.Username = "nickname");
        _test.Idp.Claims = Person("Nick", "nick@example.test", verified: true);
        _test.Idp.Claims["nickname"] = "kc-nick";

        await SignInAsync();
        var user = await UserAsync("kc-nick");
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Ct));
        await SignInAsync();

        var kept = _test.App.Services.GetRequiredService<IdentityPreviews>().LastClaims(user.Id, "keycloak");
        Assert.NotNull(kept);
        Assert.Equal("kc-nick", kept.Value.Claims.GetProperty("nickname").GetString());
        Assert.False(kept.Value.Claims.TryGetProperty("nonce", out _));
    }

    [Fact]
    public async Task A_new_account_takes_only_an_address_the_provider_vouches_for_and_no_other_account_has()
    {
        await _test.ConfigureAsync();
        var victim = await _test.AddUserAsync("victim", GroupLevels.User, change: u =>
        {
            u.PasswordHash = HomePort.Web.Auth.LocalPasswords.Hash(u, "Victim-pass-1");
            (u.PrincipalName, u.OtherEmails) = ("victim@corp.example", "victim@example.test");
        });

        var unverified = await CreateAsync("att-1", "victim@example.test", verified: false);
        var takenOther = await CreateAsync("att-2", "victim@example.test", verified: true);
        var takenPrincipal = await CreateAsync("att-3", "victim@corp.example", verified: true);
        var fresh = await CreateAsync("att-4", "fresh@example.test", verified: true);

        // An other address is only where the victim's mail goes, so it doesn't keep the address from anyone.
        Assert.Equal([null, "victim@example.test", null, "fresh@example.test"], new[] { unverified.Email, takenOther.Email, takenPrincipal.Email, fresh.Email });
        // The victim still signs in by their principal name, and a later sync never takes it either.
        using (var signIn = await SigninFixture.CompatLoginAsync(_test.Client(), SigninFixture.NewIp(), ("username", "victim@corp.example"), ("password", "Victim-pass-1")))
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        }

        await CreateAsync("att-4", "victim@corp.example", verified: true);
        Assert.Equal("fresh@example.test", (await UserAsync("att-4")).Email);
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.UserId == fresh.Id && a.Action == "user.attributes-collision" && a.Detail!.Contains($"account {victim.Id}"), Ct)));
    }

    [Fact]
    public async Task An_entra_guest_manages_only_the_display_name_while_a_member_manages_the_names_too()
    {
        const string Tenant = "11111111-0000-4000-8000-00000000abcd";
        _test.Idp.TokenIssuer = $"{FakeIdp.Issuer}/{Tenant}/v2.0";
        await _test.ConfigureAsync("entra", provider: p => p.TenantId = Tenant);
        _test.Idp.Claims = new() { ["sub"] = "g", ["oid"] = "o-guest", ["tid"] = Tenant, ["name"] = "Guest User", ["preferred_username"] = "guest@other.example", ["idp"] = "https://sts.windows.net/another-tenant/" };
        await SignInAsync("entra");
        _test.Idp.Claims = new() { ["sub"] = "m", ["oid"] = "o-member", ["tid"] = Tenant, ["name"] = "Member", ["preferred_username"] = "member@example.test", ["email"] = "member@example.test" };
        await SignInAsync("entra");

        var guest = await UserAsync("guest@other.example");
        var member = await UserAsync("member@example.test");
        await _test.WithDbAsync(async db =>
        {
            Assert.Equal([IdentityField.DisplayName], (await UserIdentity.ManagedFieldsAsync(db, guest.Id, Ct)).Keys);
            // Other addresses aren't mapped for Entra by default.
            Assert.Equal([IdentityField.DisplayName, IdentityField.Username, IdentityField.PrincipalName, IdentityField.Email], (await UserIdentity.ManagedFieldsAsync(db, member.Id, Ct)).Keys.Order());
            Assert.Null(await HomePort.Web.Users.UserRules.CheckEmailChangeAsync(db, "guest.own@example.test", guest.Id, Ct));
            return true;
        });
        Assert.Equal(("Guest User", (string?)null, (string?)null), (guest.DisplayName, guest.PrincipalName, guest.Email));
        Assert.Equal(("Member", "member@example.test", "member@example.test"), (member.DisplayName, member.PrincipalName, member.Email));
    }

    private async Task<User> CreateAsync(string username, string email, bool verified)
    {
        _test.Idp.Claims = new() { ["sub"] = "sub-" + username, ["preferred_username"] = username, ["email"] = email, ["email_verified"] = verified };
        await SignInAsync();
        return await UserAsync(username);
    }

    private static Dictionary<string, object> Person(string name, string email, bool verified) => new()
    {
        ["sub"] = "sub-kc",
        ["preferred_username"] = "kc-user",
        ["name"] = name,
        ["email"] = email,
        ["email_verified"] = verified,
        ["alt_mails"] = new[] { "Kay.Alt@example.test", email },
    };

    [Fact]
    public async Task A_long_username_is_checked_as_it_will_be_stored()
    {
        await _test.ConfigureAsync();
        var principal = new string('p', 87) + "@corp.example";
        Assert.Equal(100, principal.Length);
        await _test.AddUserAsync("long-victim", GroupLevels.User, change: u => u.PrincipalName = principal);
        // Too long for a user name, so the flow falls back to the claim as it is; only its first 100 characters would be kept.
        _test.Idp.Claims = new() { ["sub"] = "sub-long", ["preferred_username"] = principal + "-and-more" };
        var signIns = _test.SignIns.Count;

        using var client = _test.Client();
        using var response = await _test.SignInAsync(client);

        Assert.Contains("long sign-in name or email address of another HomePort account", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(signIns, _test.SignIns.Count);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Username == principal, Ct)));
        Assert.Equal(new string('x', 99), OidcAccounts.StoredUsername(new string('x', 99) + "\uD83D\uDE00"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Entra_asks_graph_for_other_mails_only_while_other_addresses_are_read(bool otherEmailsOn, bool graphCalled)
    {
        const string Tenant = "11111111-0000-4000-8000-00000000abce";
        _test.Idp.TokenIssuer = $"{FakeIdp.Issuer}/{Tenant}/v2.0";
        await _test.ConfigureAsync("entra", provider: p =>
        {
            p.TenantId = Tenant;
            p.Attributes.GraphOtherMails = true;
            p.Attributes.SetSyncs(IdentityField.OtherEmails, otherEmailsOn);
        });
        _test.Idp.Claims = new() { ["sub"] = "m", ["oid"] = "o-graph", ["tid"] = Tenant, ["name"] = "Graph Member", ["preferred_username"] = "graph@example.test" };

        await SignInAsync("entra");

        Assert.Equal(graphCalled, _test.Idp.GraphRequests.Any(r => r.Url.AbsolutePath == "/v1.0/me"));
    }

    [Fact]
    public async Task Entra_using_only_the_id_token_never_asks_graph_for_other_mails()
    {
        const string Tenant = "11111111-0000-4000-8000-00000000abd0";
        _test.Idp.TokenIssuer = $"{FakeIdp.Issuer}/{Tenant}/v2.0";
        await _test.ConfigureAsync("entra", provider: p =>
        {
            p.TenantId = Tenant;
            p.IdTokenOnly = true;
            p.Attributes.GraphOtherMails = true;
            p.Attributes.SetSyncs(IdentityField.OtherEmails, true);
        });
        _test.Idp.Claims = new() { ["sub"] = "m3", ["oid"] = "o-strict-mails", ["tid"] = Tenant, ["name"] = "Strict Member", ["preferred_username"] = "strict.mails@example.test" };
        _test.Idp.GraphProfile = new { otherMails = new[] { "strict.home@example.test" } };

        await SignInAsync("entra");

        Assert.Empty(_test.Idp.GraphRequests);
        Assert.Null(await OtherEmailsAsync(_test.SignIns[^1].User.Id));
        // Nor do sign-in hooks get a token for Graph (the picture sync would use it).
        Assert.DoesNotContain("graph", _test.SignIns[^1].ProviderTokens.Keys);
    }

    [Fact]
    public async Task Entra_other_mails_from_graph_are_saved_and_kept_when_graph_fails_or_answers_something_else()
    {
        const string Tenant = "11111111-0000-4000-8000-00000000abcf";
        _test.Idp.TokenIssuer = $"{FakeIdp.Issuer}/{Tenant}/v2.0";
        await _test.ConfigureAsync("entra", provider: p =>
        {
            p.TenantId = Tenant;
            p.Attributes.GraphOtherMails = true;
            p.Attributes.SetSyncs(IdentityField.OtherEmails, true);
        });
        _test.Idp.Claims = new() { ["sub"] = "m2", ["oid"] = "o-mails", ["tid"] = Tenant, ["name"] = "Mail Member", ["preferred_username"] = "mails@example.test" };
        _test.Idp.GraphProfile = new { otherMails = new[] { "mails.home@example.test", "MAILS.HOME@example.test", "mails.work@example.test" } };

        await SignInAsync("entra");
        var userId = _test.SignIns[^1].User.Id;
        string[] saved = ["mails.home@example.test", "mails.work@example.test"];
        Assert.Equal(saved, (await OtherEmailsAsync(userId))?.Split('\n'));

        // Graph down, an answer without the list, or a list that isn't one: the saved addresses stay.
        _test.Idp.GraphProfileStatus = HttpStatusCode.ServiceUnavailable;
        await SignInAsync("entra");
        _test.Idp.GraphProfileStatus = HttpStatusCode.OK;
        foreach (var answer in new object[] { new { error = "not a profile" }, new { otherMails = "mails.other@example.test" } })
        {
            _test.Idp.GraphProfile = answer;
            await SignInAsync("entra");
        }

        Assert.Equal(4, _test.Idp.GraphRequests.Count(r => r.Url.AbsolutePath == "/v1.0/me"));
        Assert.Equal(saved, (await OtherEmailsAsync(userId))?.Split('\n'));
    }

    private Task<string?> OtherEmailsAsync(int userId) =>
        _test.WithDbAsync(db => db.Users.Where(u => u.Id == userId).Select(u => u.OtherEmails).SingleAsync(Ct));

    private async Task SignInAsync(string provider = "keycloak")
    {
        using var client = _test.Client();
        using var response = await _test.SignInAsync(client, provider);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private Task<User> UserAsync(string username) =>
        _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == username, Ct));
}
