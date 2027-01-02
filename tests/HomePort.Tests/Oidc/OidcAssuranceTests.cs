using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace HomePort.Tests.Oidc;

/// <summary>Signing-key pins and two-factor from the provider (amr, acr), against the fake provider.</summary>
public sealed partial class OidcAssuranceTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    // RFC 7638 §3.1's own example key and thumbprint.
    [Fact]
    public void A_thumbprint_matches_the_rfc_7638_example()
    {
        var key = new JsonWebKey("""
            {"kty":"RSA","e":"AQAB","alg":"RS256","kid":"2011-04-29","n":"0vx7agoebGcQSuuPiLJXZptN9nndrQmbXEps2aiAFbWhM78LhWx4cbbfAAtVT86zwu1RK7aPFFxuhDR1L6tSoc_BJECPebWKRXjBZCiFV4n3oknjhMstn64tZ_2W-5JsGY4Hc5n9yBXArwl93lqt7_RN5w6Cf0h4QyQ5v-65YGjQR0_FDW2QvzqY368QQMicAtaSqzs8KJZgnYb9c7d0zgdAZHzu6qMQvRL5hajrn1n91CbOpbISD08qNLyrdkt-bFTWhAI4vMQFh6WeZu0fM4lFd2NcRwr3XPksINHaQ-G_xBniIqbw0Ls1jF44-csFCur-kEgU8awapJzKnqDKgw"}
            """);

        Assert.Equal("NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs", OidcKeyPins.Thumbprint(key));
    }

    [Fact]
    public async Task With_the_signing_key_pinned_the_sign_in_works()
    {
        await _test.ConfigureAsync(provider: p => p.PinnedKeys = [_test.Idp.Thumbprint()]);
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("http://localhost/", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task With_keys_pinned_unsigned_userinfo_is_not_used()
    {
        await _test.ConfigureAsync(provider: p => p.PinnedKeys = [_test.Idp.Thumbprint()]);
        _test.Idp.UserInfo = new() { ["sub"] = "sub-alice", ["preferred_username"] = "alice.userinfo" };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Username == "alice.userinfo", Ct)));
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
    }

    [Fact]
    public async Task A_key_the_provider_publishes_but_nobody_pinned_is_refused()
    {
        await _test.ConfigureAsync(provider: p => p.PinnedKeys = [_test.Idp.Thumbprint()]);
        _test.Idp.PublishSecondKey = true;
        _test.Idp.SignWithSecondKey = true;
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Contains("isn&#x27;t pinned in HomePort", html, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Pinning_both_keys_lets_the_provider_rotate()
    {
        await _test.ConfigureAsync(provider: p => p.PinnedKeys = [_test.Idp.Thumbprint(), _test.Idp.Thumbprint(second: true) + "="]);
        _test.Idp.PublishSecondKey = true;
        _test.Idp.SignWithSecondKey = true;
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
    }

    [Fact]
    public async Task The_admin_page_lists_each_published_key_with_its_thumbprint()
    {
        _test.Idp.PublishSecondKey = true;

        var keys = await _test.App.Services.GetRequiredService<OidcHttp>().GetPublishedKeysAsync(FakeIdp.Issuer + "/jwks", Ct);

        Assert.Equal(new[] { ("test-key", "RS256", _test.Idp.Thumbprint()), ("test-key-2", "RS256", _test.Idp.Thumbprint(second: true)) }, keys.Select(k => (k.KeyId!, k.Algorithm!, k.Thumbprint!)));
    }

    [Fact]
    public async Task The_security_card_shows_the_saved_two_factor_settings()
    {
        await _test.ConfigureAsync(provider: p => (p.TwoFactor, p.TwoFactorAcr) = (OidcProviderSettings.TwoFactorEveryone, "urn:example:acr:mfa"));
        using var client = await _test.SignedInClientAsync(await _test.AddUserAsync("card-admin", GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct);

        Assert.Contains("value=\"urn:example:acr:mfa\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings.TwoFactor", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Saving_refuses_a_pin_that_isnt_a_thumbprint()
    {
        Assert.True(OidcKeyPins.IsWellFormed("NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs"));
        Assert.False(OidcKeyPins.IsWellFormed("NzbLsXh8uDCcd+6MNwXF4W/7noWXFZAfHkxZsRGC9Xs"));
        Assert.False(OidcKeyPins.IsWellFormed("too-short"));
    }

    [Theory]
    [InlineData("mfa", null, null, true)]
    [InlineData("pwd otp", null, null, true)]
    [InlineData("pwd hwk", null, null, true)]
    [InlineData("pwd swk", null, null, true)]
    [InlineData("pwd fido", null, null, true)]
    [InlineData("pwd sms", null, null, true)]
    [InlineData("pwd", null, null, false)]
    [InlineData("otp", null, null, false)]
    [InlineData("pwd kba", null, null, false)]
    [InlineData("", "urn:ship:acr:mfa", "urn:ship:acr:mfa", true)]
    [InlineData("pwd", "urn:ship:acr:pwd", "urn:ship:acr:mfa", false)]
    [InlineData("pwd", "urn:ship:acr:mfa", "", false)]
    [InlineData("", null, "urn:ship:acr:mfa", false)]
    public void Amr_and_acr_prove_a_second_step(string amr, string? acr, string? mfaAcr, bool proved) =>
        Assert.Equal(proved, OidcAssurance.ProvesSecondFactor(amr.Split(' ', StringSplitOptions.RemoveEmptyEntries), acr, mfaAcr));

    [Theory]
    [InlineData(OidcProviderSettings.TwoFactorNone, GroupLevels.Admin, false)]
    [InlineData(OidcProviderSettings.TwoFactorAdmins, GroupLevels.Admin, true)]
    [InlineData(OidcProviderSettings.TwoFactorAdmins, GroupLevels.CoAdmin, true)]
    [InlineData(OidcProviderSettings.TwoFactorAdmins, GroupLevels.PowerUser, false)]
    [InlineData(OidcProviderSettings.TwoFactorAdmins, GroupLevels.User, false)]
    [InlineData(OidcProviderSettings.TwoFactorEveryone, GroupLevels.User, true)]
    [InlineData("nonsense", GroupLevels.Admin, false)]
    public void Admins_or_everyone(string rule, int groupId, bool required) => Assert.Equal(required, OidcAssurance.Requires(rule, groupId));

    // Columns: trust the provider, required, proved, already retried, can retry, has a HomePort code.
    [Theory]
    [InlineData(true, false, false, false, false, true, nameof(TwoFactorStep.Continue))]
    [InlineData(true, true, true, false, true, true, nameof(TwoFactorStep.Continue))]
    [InlineData(true, true, false, false, true, false, nameof(TwoFactorStep.RetryAtProvider))]
    [InlineData(true, true, false, true, true, true, nameof(TwoFactorStep.AskHomePortCode))]
    [InlineData(true, true, false, true, true, false, nameof(TwoFactorStep.Refuse))]
    [InlineData(true, true, false, false, false, false, nameof(TwoFactorStep.Refuse))]
    [InlineData(false, false, true, false, true, true, nameof(TwoFactorStep.AskHomePortCode))]
    [InlineData(false, false, true, false, true, false, nameof(TwoFactorStep.Continue))]
    [InlineData(false, true, true, false, true, false, nameof(TwoFactorStep.Refuse))]
    public void What_a_sign_in_does_about_the_second_step(bool trust, bool required, bool proved, bool retried, bool canRetry, bool hasCode, string expected)
    {
        var provider = new OidcProviderSettings { TrustProviderTwoFactor = trust, TwoFactor = required ? OidcProviderSettings.TwoFactorEveryone : OidcProviderSettings.TwoFactorNone };

        Assert.Equal(expected, OidcAssurance.Decide(provider, GroupLevels.User, proved, retried, canRetry, hasCode).ToString());
    }

    [Fact]
    public async Task The_session_keeps_amr_acr_auth_time_and_sid()
    {
        await _test.ConfigureAsync();
        var authTime = DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds();
        _test.Idp.Claims["amr"] = new[] { "pwd", "mfa" };
        _test.Idp.Claims["acr"] = "urn:example:acr:silver";
        _test.Idp.Claims["auth_time"] = authTime;
        _test.Idp.Claims["sid"] = "provider-session-1";
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        var session = await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct));
        Assert.Equal("pwd mfa", session.Amr);
        Assert.Equal("urn:example:acr:silver", session.Acr);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(authTime).UtcDateTime, session.AuthTime);
        Assert.Equal("provider-session-1", session.ProviderSid);
        Assert.Equal(OidcAssurance.ByProvider, session.SecondFactor);
        // Only kept while "sign out at the provider too" is on.
        Assert.Null(session.IdTokenHint);
    }

    [Fact]
    public async Task The_session_keeps_the_password_expiry_the_provider_names()
    {
        await _test.ConfigureAsync();
        var expires = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
        _test.Idp.Claims["ship_pwd_expires_at"] = expires;
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        var session = await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(expires).UtcDateTime, session.PasswordExpires);
    }

    [Fact]
    public async Task An_admin_without_a_second_step_is_refused_and_gets_no_session()
    {
        await ConfigureAdminsRequiredAsync();
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Contains("needs a second sign-in step", html, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
        // A first sign-in makes its account only once it passed its second step.
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
        var refusal = await _test.WithDbAsync(db => db.AuditLog.SingleAsync(a => a.Action == "signin.oidc-refused", Ct));
        Assert.Null(refusal.UserId);
        Assert.EndsWith("; no account was made", refusal.Detail, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "user.create", Ct)));
    }

    [Fact]
    public async Task An_admin_rule_leaves_people_mapped_elsewhere_alone_and_everyone_holds_them_too()
    {
        await ConfigureAdminsRequiredAsync();
        _test.Idp.Claims["groups"] = new[] { "Staff" };
        using (var client = _test.Client())
        {
            using var signedIn = await _test.SignInAsync(client);
            Assert.Equal("http://localhost/", signedIn.Headers.Location!.ToString());
        }

        await _test.ConfigureAsync(provider: p => p.TwoFactor = OidcProviderSettings.TwoFactorEveryone);
        using var again = _test.Client();
        using var refused = await _test.SignInAsync(again);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("needs a second sign-in step", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_refused_for_its_second_step_leaves_the_account_in_its_group()
    {
        await ConfigureAdminsRequiredAsync(p => p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn);
        _test.Idp.Claims["groups"] = new[] { "Staff" };
        using (var client = _test.Client())
        {
            using var signedIn = await _test.SignInAsync(client);
            Assert.Equal("http://localhost/", signedIn.Headers.Location!.ToString());
        }

        // Now in the provider's Owners group (Admin here), signed in with a password only.
        _test.Idp.Claims["groups"] = new[] { "Owners" };
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var again = _test.Client();
        using var refused = await _test.SignInAsync(again);

        Assert.Contains("needs a second sign-in step", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(GroupLevels.User, await _test.WithDbAsync(db => db.Users.Select(u => u.GroupId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_stamp_changed_before_finishing_starts_no_session()
    {
        var (scope, http, user, account) = await FinishingAsync();
        await using var _ = scope;

        await Assert.ThrowsAsync<OidcSignInException>(() =>
            OidcFlow.FinishSignInAsync(http, user, new OidcSessionInfo("keycloak", null, null, null, null, null, null), [], account, "an-older-stamp", Ct));

        Assert.Equal(1, await _test.WithDbAsync(db => db.Sessions.CountAsync(Ct)));
    }

    [Fact]
    public async Task A_provider_session_already_logged_out_starts_no_session()
    {
        var (scope, http, user, account) = await FinishingAsync();
        await using var _ = scope;
        _test.App.Services.GetRequiredService<OidcRecentLogouts>().Note("keycloak", "sid-waiting", signed: true);

        await Assert.ThrowsAsync<OidcSignInException>(() => OidcFlow.FinishSignInAsync(
            http, user, new OidcSessionInfo("keycloak", null, null, null, "sid-waiting", OidcAssurance.ByHomePort, null), [], account, user.SecurityStamp, Ct));

        Assert.Equal(1, await _test.WithDbAsync(db => db.Sessions.CountAsync(Ct)));
    }

    [Fact]
    public async Task A_logout_naming_the_person_after_their_sign_in_began_ends_it()
    {
        var (scope, http, user, account) = await FinishingAsync();
        await using var _ = scope;
        var info = new OidcSessionInfo("keycloak", null, null, null, null, null, null);
        _test.App.Services.GetRequiredService<OidcRecentLogouts>().NoteSubject("keycloak", account.Subject);

        await Assert.ThrowsAsync<OidcSignInException>(() => OidcFlow.FinishSignInAsync(http, user, info, [], account, user.SecurityStamp, Ct));
        Assert.Equal(1, await _test.WithDbAsync(db => db.Sessions.CountAsync(Ct)));

        // A sign-in that began after the logout goes ahead, even within the same second.
        Assert.True(await OidcFlow.FinishSignInAsync(http, user, info, [], account with { Started = _test.Time.GetUtcNow().AddMilliseconds(5) }, user.SecurityStamp, Ct));
    }

    [Fact]
    public async Task A_promotion_while_finishing_is_judged_on_the_new_group()
    {
        var (scope, http, user, account) = await FinishingAsync(p => p.TwoFactor = OidcProviderSettings.TwoFactorAdmins);
        await using var _ = scope;
        // An admin makes her Admin after this sign-in loaded her account (no stamp change).
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Ct));

        await Assert.ThrowsAsync<OidcSignInException>(() =>
            OidcFlow.FinishSignInAsync(http, user, new OidcSessionInfo("keycloak", null, null, null, null, null, null), [], account, user.SecurityStamp, Ct));

        Assert.Equal(1, await _test.WithDbAsync(db => db.Sessions.CountAsync(Ct)));
    }

    // Alice signed in once (one session, her link made); then what finishing another sign-in of hers needs.
    private async Task<(AsyncServiceScope Scope, HttpContext Http, User User, OidcAccountUpdate Account)> FinishingAsync(Action<OidcProviderSettings>? provider = null)
    {
        await _test.ConfigureAsync(provider: provider);
        using (var client = _test.Client())
        {
            using var signedIn = await _test.SignInAsync(client);
        }

        var link = await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct));
        var scope = _test.App.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Users.SingleAsync(u => u.Id == link.UserId, Ct);
        return (scope, new DefaultHttpContext { RequestServices = scope.ServiceProvider }, user, new OidcAccountUpdate(link.Issuer, link.Subject, OidcConnection.IdOf(new OidcProviderSettings()), null, false, _test.Time.GetUtcNow().AddMinutes(-1)));
    }

    [Fact]
    public async Task Without_a_second_step_it_asks_the_provider_once_more_then_refuses()
    {
        await ConfigureAdminsRequiredAsync(p => p.TwoFactorAcr = "urn:example:acr:mfa");
        using var client = _test.Client();

        using var first = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        var retry = first.Headers.Location!;
        Assert.StartsWith(FakeIdp.Issuer + "/authorize?", retry.ToString(), StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(retry.Query);
        Assert.Equal("urn:example:acr:mfa", query["acr_values"].ToString());
        Assert.Equal("login", query["prompt"].ToString());
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));

        // The provider still doesn't say so: no third round, and still no account.
        using var second = await CallbackAsync(client, retry);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains("needs a second sign-in step", await second.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));

        // Asked again, the provider's acr says it did.
        using var third = await _test.SignInAsync(client);
        _test.Idp.Claims["acr"] = "urn:example:acr:mfa";
        using var done = await CallbackAsync(client, third.Headers.Location!);
        Assert.Equal("http://localhost/", done.Headers.Location!.ToString());
        Assert.Equal(OidcAssurance.ByProvider, (await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).SecondFactor);
        Assert.Equal(GroupLevels.Admin, await _test.WithDbAsync(db => db.ExternalLogins.Select(l => l.User!.GroupId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_second_step_at_the_provider_skips_homeports_own_code()
    {
        await _test.ConfigureAsync();
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        await AddTotpAsync(alice);
        _test.Idp.Claims["amr"] = new[] { "mfa" };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal("http://localhost/", response.Headers.Location!.ToString());
        Assert.Equal(OidcAssurance.ByProvider, (await _test.WithDbAsync(db => db.Sessions.SingleAsync(s => s.UserId == alice.Id, Ct))).SecondFactor);
        var page = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        Assert.Contains("Two-step verification: done at Keycloak", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Not_trusting_the_provider_asks_for_homeports_code_before_any_session()
    {
        await _test.ConfigureAsync(provider: p => p.TrustProviderTwoFactor = false);
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        await AddTotpAsync(alice);
        _test.Idp.Claims["amr"] = new[] { "mfa" };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal($"{AuthSetup.SignInPath}?{OidcTwoStep.QueryFlag}=1", response.Headers.Location!.ToString());
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
        var page = await client.GetStringAsync(response.Headers.Location, Ct);
        Assert.Contains("You signed in with Keycloak. HomePort also needs the code from your authenticator app.", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Starting_over_from_homeports_code_keeps_where_the_sign_in_was_going()
    {
        await _test.ConfigureAsync(provider: p => p.TrustProviderTwoFactor = false);
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        await AddTotpAsync(alice);
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize?rd=%2Ftabs%2F2", UriKind.Relative), Ct);
        var authorize = start.Headers.Location!;

        using var callback = await CallbackAsync(client, authorize);
        var page = await client.GetStringAsync(callback.Headers.Location, Ct);

        Assert.Contains("href=\"/signin?rd=%2Ftabs%2F2\">Start over</a>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Homeports_code_finishes_the_sign_in_with_the_held_back_group_and_return_address()
    {
        await _test.ConfigureAsync(
            global: g => (g.GroupMappings, g.UpdateGroupsOnLogin) = (new() { ["Owners"] = GroupLevels.PowerUser }, true),
            provider: p => p.TrustProviderTwoFactor = false);
        _test.Idp.Claims["groups"] = new[] { "Owners" };
        _test.Idp.Claims["name"] = "Alice Example";
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        await AddTotpAsync(alice);
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize?rd=%2Ftabs%2F2", UriKind.Relative), Ct);
        using var callback = await CallbackAsync(client, start.Headers.Location!);
        Assert.Equal((GroupLevels.User, (string?)null), await GroupAndNameAsync(alice.Id));

        var page = new Uri(callback.Headers.Location!.OriginalString, UriKind.Relative);
        var html = await client.GetStringAsync(page, Ct);
        var code = Totp.Code("JBSWY3DPEHPK3PXP", Totp.StepAt(_test.Time.GetUtcNow()));
        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", code));

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.EndsWith("/tabs/2", done.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var session = await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct));
        Assert.Equal(OidcAssurance.ByHomePort, session.SecondFactor);
        Assert.Equal((GroupLevels.PowerUser, (string?)"Alice Example"), await GroupAndNameAsync(alice.Id));
        Assert.Null(_test.App.Services.GetRequiredService<TwoFactorPending>().Get(PendingKey().Match(html).Groups[1].Value));
    }

    [Theory]
    [InlineData(GroupLevels.Admin, GroupLevels.User, GroupLevels.User)]
    [InlineData(GroupLevels.User, GroupLevels.CoAdmin, GroupLevels.CoAdmin)]
    public async Task A_mapping_held_while_the_code_is_asked_changes_nobody(int mapped, int had, int expected)
    {
        void Provider(OidcProviderSettings p) => p.TrustProviderTwoFactor = false;
        void Global(OidcSettings g) => (g.GroupMappings, g.UpdateGroupsOnLogin) = (new() { ["Crew"] = mapped }, true);
        await _test.ConfigureAsync(global: Global, provider: Provider);
        _test.Idp.Claims["groups"] = new[] { "Crew" };
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        using (var first = _test.Client())
        {
            // Linked by a first sign-in that gives no level.
            _test.Idp.Claims["groups"] = Array.Empty<string>();
            using var linked = await _test.SignInAsync(first);
        }

        _test.Idp.Claims["groups"] = new[] { "Crew" };
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == alice.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, had), Ct));
        await _test.AddUserAsync("other-admin", GroupLevels.Admin, "other-admin@example.test");
        await AddTotpAsync(alice);
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct);
        using var callback = await CallbackAsync(client, start.Headers.Location!);
        var page = new Uri(callback.Headers.Location!.OriginalString, UriKind.Relative);
        var html = await client.GetStringAsync(page, Ct);

        // Connect SHIP holds it while she looks for her code.
        await _test.ConfigureAsync(global: Global, provider: p =>
        {
            Provider(p);
            p.HeldGroups = ["crew"];
        });
        var code = Totp.Code("JBSWY3DPEHPK3PXP", Totp.StepAt(_test.Time.GetUtcNow()));
        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", code));

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(OidcAssurance.ByHomePort, (await _test.WithDbAsync(db => db.Sessions.OrderByDescending(s => s.Created).FirstAsync(s => s.UserId == alice.Id, Ct))).SecondFactor);
        Assert.Equal(expected, (await GroupAndNameAsync(alice.Id)).Item1);
    }

    [Fact]
    public async Task A_held_mapping_that_comes_back_while_the_code_is_asked_counts_as_held()
    {
        void Provider(OidcProviderSettings p) => (p.TrustProviderTwoFactor, p.HeldGroups) = (false, ["Crew"]);
        var mappings = new Dictionary<string, int> { ["Owners"] = GroupLevels.Admin };
        void Global(OidcSettings g) => (g.GroupMappings, g.UpdateGroupsOnLogin) = (mappings, true);
        await _test.ConfigureAsync(global: Global, provider: Provider);
        _test.Idp.Claims["groups"] = new[] { "Crew" };
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        using (var first = _test.Client())
        {
            // Linked by a first sign-in that gives no level.
            _test.Idp.Claims["groups"] = Array.Empty<string>();
            using var linked = await _test.SignInAsync(first);
        }

        _test.Idp.Claims["groups"] = new[] { "Crew@example.test/Owners" };
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == alice.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Ct));
        await _test.AddUserAsync("other-admin", GroupLevels.Admin, "other-admin@example.test");
        await AddTotpAsync(alice);
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct);
        using var callback = await CallbackAsync(client, start.Headers.Location!);
        var page = new Uri(callback.Headers.Location!.OriginalString, UriKind.Relative);
        var html = await client.GetStringAsync(page, Ct);

        // An Admin maps the waiting name again while she looks for her code.
        mappings["Crew"] = GroupLevels.Admin;
        await _test.ConfigureAsync(global: Global, provider: Provider);
        var code = Totp.Code("JBSWY3DPEHPK3PXP", Totp.StepAt(_test.Time.GetUtcNow()));
        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", code));

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(OidcAssurance.ByHomePort, (await _test.WithDbAsync(db => db.Sessions.OrderByDescending(s => s.Created).FirstAsync(s => s.UserId == alice.Id, Ct))).SecondFactor);
        Assert.Equal(GroupLevels.User, (await GroupAndNameAsync(alice.Id)).Item1);
    }

    [Theory]
    [InlineData("asked again by the provider")]
    [InlineData("set up after a refusal")]
    public async Task A_mapping_held_while_the_second_step_is_done_there_changes_nobody(string how)
    {
        var again = how == "asked again by the provider";
        void Rules(OidcProviderSettings p) =>
            (p.UpdateGroupsOnLogin, p.TwoFactorAcr) = (OidcProviderSettings.UpdateOn, again ? "urn:example:acr:mfa" : string.Empty);
        await ConfigureAdminsRequiredAsync(Rules);
        _test.Idp.Claims["groups"] = new[] { "Staff" };
        using (var first = _test.Client())
        {
            using var linked = await _test.SignInAsync(first);
        }

        _test.Idp.Claims["groups"] = new[] { "Owners" };
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();
        using var asked = await _test.SignInAsync(client);
        Assert.Equal(again ? HttpStatusCode.Redirect : HttpStatusCode.OK, asked.StatusCode);

        // Connect SHIP holds it while they set up or do their second step.
        await ConfigureAdminsRequiredAsync(p =>
        {
            Rules(p);
            p.HeldGroups = ["Owners"];
        });
        _test.Idp.Claims["amr"] = new[] { "mfa" };
        _test.Idp.Claims["acr"] = "urn:example:acr:mfa";
        using var done = again ? await CallbackAsync(client, asked.Headers.Location!) : await _test.SignInAsync(client);

        Assert.Equal("http://localhost/", done.Headers.Location!.ToString());
        Assert.Equal(GroupLevels.User, await _test.WithDbAsync(db => db.Users.Select(u => u.GroupId).SingleAsync(Ct)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirming_its_you_at_the_provider_changes_no_level(bool held)
    {
        // For setting up a second step in HomePort, say. The groups in the answer count for nothing, whether or not their mapping waits.
        void Rules(OidcProviderSettings p) => p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn;
        await ConfigureAdminsRequiredAsync(Rules);
        _test.Idp.Claims["groups"] = new[] { "Staff" };
        using var client = _test.Client();
        using (await _test.SignInAsync(client))
        {
        }

        await EarlierAsync();
        using var start = await client.GetAsync(new Uri("/oidc/keycloak/confirm?signins=1&rd=%2Faccount%2Fsecurity", UriKind.Relative), Ct);
        Assert.StartsWith(FakeIdp.Issuer + "/authorize", start.Headers.Location!.OriginalString, StringComparison.Ordinal);
        if (held)
        {
            await ConfigureAdminsRequiredAsync(p =>
            {
                Rules(p);
                p.HeldGroups = ["Owners"];
            });
            await EarlierAsync();
        }

        _test.Idp.Claims["groups"] = new[] { "Owners" };
        _test.Idp.Claims["amr"] = new[] { "mfa" };
        using var back = await CallbackAsync(client, start.Headers.Location!);

        Assert.Equal("/account/security", back.Headers.Location!.OriginalString);
        Assert.Equal(GroupLevels.User, await _test.WithDbAsync(db => db.Users.Select(u => u.GroupId).SingleAsync(Ct)));

        // Linked, and the settings saved, before the session began: otherwise it couldn't confirm anything.
        Task EarlierAsync() => _test.WithDbAsync(async db =>
        {
            await db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct);
            return await db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct);
        });
    }

    [Fact]
    public async Task A_mapping_held_before_the_level_is_saved_counts_nowhere()
    {
        var (scope, _, user, account) = await FinishingAsync(p => p.HeldGroups = ["Crew"]);
        await using var __ = scope;
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = _test.Time.GetUtcNow().UtcDateTime;
        // What a sign-in, a linked one or a re-check read before it was held.
        var older = MappedLevel.Of([new MappedMatch("Crew", ["Crew"], GroupLevels.Admin, false), new MappedMatch("Family", ["Family"], GroupLevels.PowerUser, false)], OidcSettings.ModeHighest);
        Assert.Equal(GroupLevels.Admin, older.Group);

        var (group, _) = await OidcAccounts.RefreshAsync(
            db, new OidcSettings(), "keycloak", account.Connection, "Keycloak", account.Issuer, account.Subject, older, updateGroups: true, user.Id, now, NullLogger.Instance, Ct);
        Assert.Equal(GroupLevels.PowerUser, group);

        // A new account planned with the level it gave isn't made; the next try gives the other one.
        var identity = new OidcIdentity(account.Issuer, "new-subject", "newcomer", null, null, []);
        var planned = await OidcAccounts.NewAccountAsync(db, new OidcSettings(), "Keycloak", identity, older, now, Ct);
        Assert.Equal(GroupLevels.Admin, planned.GroupId);
        await Assert.ThrowsAsync<OidcSignInException>(() =>
            OidcAccounts.CreateAsync(db, new OidcSettings(), "keycloak", account.Connection, "Keycloak", identity, older, planned, now, () => false, Ct));
        Assert.False(await _test.WithDbAsync(d => d.Users.AnyAsync(u => u.Username == "newcomer", Ct)));
    }

    /// <summary>"Crew" has no mapping when the provider answers, and gets one while the code is typed.</summary>
    [Theory]
    [InlineData("waits", GroupLevels.Admin)]
    [InlineData("counts", GroupLevels.PowerUser)]
    [InlineData("none", GroupLevels.PowerUser)]
    public async Task A_mapping_that_waits_by_the_time_the_code_is_typed_keeps_the_level(string crew, int level)
    {
        void Rules(OidcProviderSettings p)
        {
            (p.LinkAdmins, p.UpdateGroupsOnLogin) = (true, OidcProviderSettings.UpdateOn);
            p.GroupMappings = new() { ["Power"] = GroupLevels.PowerUser };
        }

        await _test.ConfigureAsync(provider: Rules);
        var alice = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        // Not the last Admin, who'd stay one anyway.
        await _test.AddUserAsync("root", GroupLevels.Admin, change: u => u.PasswordHash = "x");
        await AddTotpAsync(alice);
        _test.Idp.Claims["groups"] = new[] { "Crew", "Power" };
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct);
        using var callback = await CallbackAsync(client, start.Headers.Location!);
        var page = new Uri(callback.Headers.Location!.OriginalString, UriKind.Relative);
        var html = await client.GetStringAsync(page, Ct);
        Assert.DoesNotContain("Crew", html, StringComparison.Ordinal);

        if (crew != "none")
        {
            await _test.ConfigureAsync(provider: p =>
            {
                Rules(p);
                p.GroupMappings!["Crew"] = GroupLevels.Admin;
                p.HeldGroups = crew == "waits" ? ["Crew"] : [];
            });
        }

        var code = Totp.Code("JBSWY3DPEHPK3PXP", Totp.StepAt(_test.Time.GetUtcNow()));
        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", code));

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(1, await _test.WithDbAsync(db => db.ExternalLogins.CountAsync(Ct)));
        Assert.Equal(level, await _test.WithDbAsync(db => db.Users.Where(u => u.Id == alice.Id).Select(u => u.GroupId).SingleAsync(Ct)));
        Assert.DoesNotContain(await _test.WithDbAsync(db => db.AuditLog.Select(a => a.Detail).ToListAsync(Ct)), detail => detail?.Contains("Crew", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task An_admin_is_linked_only_once_their_HomePort_code_checks_out()
    {
        await _test.ConfigureAsync(provider: p => p.LinkAdmins = true);
        var alice = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        await AddTotpAsync(alice);
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct);
        using var callback = await CallbackAsync(client, start.Headers.Location!);
        var page = new Uri(callback.Headers.Location!.OriginalString, UriKind.Relative);
        var html = await client.GetStringAsync(page, Ct);

        // Not one of the codes the real clock could accept around now.
        var step = Totp.StepAt(_test.Time.GetUtcNow());
        var accepted = Enumerable.Range(-3, 7).Select(offset => Totp.Code("JBSWY3DPEHPK3PXP", step + offset)).ToHashSet();
        var wrongCode = Enumerable.Range(0, 1_000_000).Select(n => n.ToString("D6", CultureInfo.InvariantCulture)).First(c => !accepted.Contains(c));
        using var wrong = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", wrongCode));

        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
        Assert.False(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "oidc.link", Ct)));

        html = await client.GetStringAsync(page, Ct);
        var code = Totp.Code("JBSWY3DPEHPK3PXP", Totp.StepAt(_test.Time.GetUtcNow()));
        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", code));

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(alice.Id, await _test.WithDbAsync(db => db.ExternalLogins.Select(l => l.UserId).SingleAsync(Ct)));
        Assert.Equal(1, await _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == "oidc.link", Ct)));
        Assert.NotNull((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == alice.Id, Ct))).LastLogin);
        Assert.NotNull(_test.App.Services.GetRequiredService<IdentityPreviews>().LastClaims(alice.Id, "keycloak"));
    }

    [Fact]
    public async Task A_provider_proved_second_step_links_an_admin_without_the_HomePort_code()
    {
        await _test.ConfigureAsync(provider: p => p.LinkAdmins = true);
        _test.Idp.Claims["amr"] = new[] { "mfa" };
        var alice = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        await AddTotpAsync(alice);
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct);
        using var callback = await CallbackAsync(client, start.Headers.Location!);

        Assert.Equal(alice.Id, await _test.WithDbAsync(db => db.ExternalLogins.Select(l => l.UserId).SingleAsync(Ct)));
    }

    private Task<(int, string?)> GroupAndNameAsync(int userId) => _test.WithDbAsync(async db =>
    {
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, Ct);
        return (user.GroupId, user.DisplayName);
    });

    [GeneratedRegex("name=\"PendingKey\" value=\"([^\"]+)\"")]
    private static partial Regex PendingKey();

    private Task ConfigureAdminsRequiredAsync(Action<OidcProviderSettings>? more = null)
    {
        _test.Idp.Claims["groups"] = new[] { "Owners" };
        return _test.ConfigureAsync(
            global: g => g.GroupMappings = new() { ["Owners"] = GroupLevels.Admin, ["Staff"] = GroupLevels.User },
            provider: p =>
            {
                p.TwoFactor = OidcProviderSettings.TwoFactorAdmins;
                more?.Invoke(p);
            });
    }

    private async Task<HttpResponseMessage> CallbackAsync(HttpClient client, Uri authorizeUrl)
    {
        var code = _test.Idp.Approve(authorizeUrl);
        var state = QueryHelpers.ParseQuery(authorizeUrl.Query)["state"].ToString();
        return await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={code}&state={state}", UriKind.Relative), Ct);
    }

    private async Task AddTotpAsync(User user)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXP", Ct);
    }
}
