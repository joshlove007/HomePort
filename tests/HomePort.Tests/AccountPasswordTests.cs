using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>People changing their own password on <c>/account/security</c>.</summary>
public sealed class AccountPasswordTests : IClassFixture<SigninFixture>
{
    private const string OldPassword = "Old-horse-battery-1";
    private const string NewPassword = "New-staple-correct-2";
    private static readonly Uri SecurityPage = new("/account/security", UriKind.Relative);

    private readonly SigninFixture _fixture;

    public AccountPasswordTests(SigninFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Changing_the_password_keeps_this_session_ends_the_others_and_is_audited()
    {
        await UseAsync(new LdapSettings(), new SigninSettings());
        var user = await _fixture.AddUserAsync("pw-changer", OldPassword);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        using var otherDevice = await _fixture.Factory.SignedInClientAsync(user);

        using var response = await PostAsync(client, SigninFixture.NewIp(), OldPassword, NewPassword, NewPassword);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account/security?password=changed&ended=1", response.Headers.Location!.PathAndQuery);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/account/security?password=changed&ended=1", UriKind.Relative), Cancel));
        Assert.Contains("Your password is changed. 1 other session was signed out.", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await otherDevice.GetAsync(SecurityPage, Cancel)).StatusCode);

        var saved = await _fixture.ReloadAsync(user.Id);
        Assert.True(LocalPasswords.Verify(saved, NewPassword, out _));
        Assert.False(LocalPasswords.Verify(saved, OldPassword, out _));
        Assert.NotEqual(user.SecurityStamp, saved.SecurityStamp);
        var audit = Assert.Single(await AuditAsync(user.Id, PasswordChange.AuditAction));
        Assert.Equal($"User {user.Id} 'pw-changer': password; 1 other session(s) signed out", audit.Detail);

        // The new password signs in; the old one doesn't.
        using var withNew = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "pw-changer"), ("password", NewPassword));
        using var withOld = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "pw-changer"), ("password", OldPassword));
        Assert.Equal(HttpStatusCode.OK, withNew.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, withOld.StatusCode);
    }

    [Fact]
    public async Task A_failed_attempt_posted_from_the_changed_page_only_shows_its_error()
    {
        await UseAsync(new LdapSettings(), new SigninSettings());
        var user = await _fixture.AddUserAsync("pw-twice", OldPassword);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var changedPage = new Uri("/account/security?password=changed&ended=0", UriKind.Relative);

        using var response = await SigninFixture.PostFormAsync(client, SigninFixture.NewIp(), changedPage,
            await client.GetStringAsync(changedPage, Cancel), "password-change",
            ("CurrentPassword", "Wrong-guess-1"), ("NewPassword", NewPassword), ("ConfirmPassword", NewPassword));
        var html = await TextAsync(response);

        Assert.Contains("Your current password isn't right. Nothing was changed.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Your password is changed", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_current_password_is_refused_and_counts_towards_the_sign_in_lockout()
    {
        await UseAsync(new LdapSettings(), new SigninSettings { MaxLoginAttempts = 3, LockoutMs = 60_000 });
        var user = await _fixture.AddUserAsync("pw-guesser", OldPassword);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var ip = SigninFixture.NewIp();

        var first = await TextAsync(await PostAsync(client, ip, "Wrong-guess-1", NewPassword, NewPassword));
        var second = await TextAsync(await PostAsync(client, ip, "Wrong-guess-2", NewPassword, NewPassword));
        var third = await TextAsync(await PostAsync(client, ip, "Wrong-guess-3", NewPassword, NewPassword));
        var right = await TextAsync(await PostAsync(client, ip, OldPassword, NewPassword, NewPassword));

        Assert.Contains("Your current password isn't right. Nothing was changed.", first, StringComparison.Ordinal);
        Assert.Contains("Your current password isn't right.", second, StringComparison.Ordinal);
        Assert.Contains("Too many wrong passwords.", third, StringComparison.Ordinal);
        Assert.Contains("Too many wrong passwords.", right, StringComparison.Ordinal);
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(user.Id), OldPassword, out _));
        // The same lockout as signing in.
        using var signIn = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "pw-guesser"), ("password", OldPassword));
        Assert.NotEqual(HttpStatusCode.OK, signIn.StatusCode);

        var failures = await AuditAsync(user.Id, PasswordChange.FailedAuditAction);
        Assert.Equal(3, failures.Count);
        Assert.All(failures, entry => Assert.DoesNotContain("Wrong-guess", entry.Detail, StringComparison.Ordinal));
        Assert.Empty(await AuditAsync(user.Id, PasswordChange.AuditAction));
    }

    [Theory]
    [InlineData(NewPassword, "Different-pass-9", "The two new passwords don't match.")]
    [InlineData("short1", "short1", "Use a new password of at least 8 characters.")]
    [InlineData(OldPassword, OldPassword, "That's your current password.")]
    public async Task A_new_password_must_follow_the_rules(string next, string confirm, string message)
    {
        await UseAsync(new LdapSettings(), new SigninSettings());
        var user = await _fixture.AddUserAsync($"pw-rules-{Guid.NewGuid():N}"[..20], OldPassword);
        using var client = await _fixture.Factory.SignedInClientAsync(user);

        using var response = await PostAsync(client, SigninFixture.NewIp(), OldPassword, next, confirm);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await TextAsync(response);
        Assert.Contains(message, html, StringComparison.Ordinal);
        Assert.DoesNotContain(next, html, StringComparison.Ordinal);
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(user.Id), OldPassword, out _));
        Assert.Empty(await AuditAsync(user.Id, PasswordChange.AuditAction));
    }

    [Fact]
    public async Task Single_sign_on_and_directory_accounts_get_an_explanation_and_the_reset_link_instead()
    {
        await UseAsync(UsedDirectory(LdapSettings.Both), new SigninSettings { ResetUrl = "https://reset.example.test/forgot", ResetText = "Reset it at work" });
        var ssoOnly = await _fixture.AddUserAsync("pw-sso-only", null, change: u => u.AuthSource = "oidc");
        var directory = await _fixture.AddUserAsync("pw-directory", OldPassword, change: u => u.AuthSource = DirectoryIdentity.Provider);
        var local = await _fixture.AddUserAsync("pw-local-both", OldPassword);

        var ssoPage = await PageAsync(ssoOnly);
        var directoryPage = await PageAsync(directory);
        var localPage = await PageAsync(local);

        Assert.Contains("Your account has no HomePort password", ssoPage, StringComparison.Ordinal);
        Assert.Contains("directory (LDAP or Active Directory) password", directoryPage, StringComparison.Ordinal);
        foreach (var page in new[] { ssoPage, directoryPage })
        {
            Assert.DoesNotContain("name=\"CurrentPassword\"", page, StringComparison.Ordinal);
            Assert.Contains("href=\"https://reset.example.test/forgot\"", page, StringComparison.Ordinal);
            Assert.Contains("Reset it at work", page, StringComparison.Ordinal);
        }

        Assert.Contains("name=\"CurrentPassword\"", localPage, StringComparison.Ordinal);

        // A crafted post changes nothing either: the form isn't on their page.
        using var client = await _fixture.Factory.SignedInClientAsync(directory);
        using var crafted = await PostAsync(client, SigninFixture.NewIp(), OldPassword, NewPassword, NewPassword);
        Assert.NotEqual(HttpStatusCode.Redirect, crafted.StatusCode);
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(directory.Id), OldPassword, out _));
    }

    [Fact]
    public async Task A_local_account_linked_to_the_directory_is_a_directory_account()
    {
        await UseAsync(UsedDirectory(LdapSettings.Both), new SigninSettings());
        // What a directory sign-in to an existing local account leaves: the link, the source unchanged.
        var user = await _fixture.AddUserAsync("pw-linked-local", OldPassword);
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = "ldap://directory.example.test", Subject = "pw-linked-local", UserId = user.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        var page = await PageAsync(user);

        Assert.Equal(UserRules.LocalSource, (await _fixture.ReloadAsync(user.Id)).AuthSource);
        Assert.DoesNotContain("name=\"CurrentPassword\"", page, StringComparison.Ordinal);
        Assert.Contains("directory (LDAP or Active Directory) password", page, StringComparison.Ordinal);
        Assert.Equal(PasswordChangeResult.NotOffered, await ChangeDirectlyAsync(user));
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(user.Id), OldPassword, out _));
    }

    [Fact]
    public async Task A_session_that_ended_while_the_password_was_checked_changes_nothing()
    {
        await UseAsync(new LdapSettings(), new SigninSettings());
        var user = await _fixture.AddUserAsync("pw-signed-out", OldPassword);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        using var otherDevice = await _fixture.Factory.SignedInClientAsync(user);
        var sessions = await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.UserId == user.Id).OrderBy(s => s.Created).Select(s => s.Id).ToListAsync(Cancel));
        // Signing out revokes the session and leaves the security stamp as it was.
        await _fixture.Factory.UpdateAsync(db => db.Sessions.Where(s => s.Id == sessions[0]).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));

        Assert.Equal(PasswordChangeResult.SessionEnded, await ChangeDirectlyAsync(user, sessions[0]));
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(user.Id), OldPassword, out _));
        Assert.Equal(HttpStatusCode.OK, (await otherDevice.GetAsync(SecurityPage, Cancel)).StatusCode);
        Assert.Empty(await AuditAsync(user.Id, PasswordChange.AuditAction));
    }

    [Fact]
    public async Task Nobody_changes_a_password_while_only_the_directory_is_checked()
    {
        await UseAsync(UsedDirectory(LdapSettings.External), new SigninSettings());
        var user = await _fixture.AddUserAsync("pw-external", OldPassword);

        var page = await PageAsync(user);

        Assert.DoesNotContain("name=\"CurrentPassword\"", page, StringComparison.Ordinal);
        Assert.Contains("directory (LDAP or Active Directory) password", page, StringComparison.Ordinal);
        Assert.Equal(PasswordChangeResult.NotOffered, await ChangeDirectlyAsync(user));
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(user.Id), OldPassword, out _));
    }

    // The form isn't on the page for these accounts; this is what a crafted post would reach.
    private Task<PasswordChangeResult> ChangeDirectlyAsync(User user, string? sessionId = null) =>
        _fixture.WithScopeAsync(async services =>
        {
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
            http.User = Sessions.CreatePrincipal(user.Id, user.Username, user.GroupId, sessionId ?? $"{user.Username}-session");
            return (await PasswordChange.ChangeAsync(http, OldPassword, NewPassword, NewPassword, Cancel)).Result;
        });

    [Fact]
    public async Task The_form_needs_its_antiforgery_token_and_this_site_as_its_origin()
    {
        await UseAsync(new LdapSettings(), new SigninSettings());
        var user = await _fixture.AddUserAsync("pw-forged", OldPassword);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var fields = new Dictionary<string, string>
        {
            ["_handler"] = "password-change",
            ["CurrentPassword"] = OldPassword,
            ["NewPassword"] = NewPassword,
            ["ConfirmPassword"] = NewPassword,
        };

        using var withoutToken = await client.PostAsync(SecurityPage, new FormUrlEncodedContent(fields), Cancel);

        var html = await client.GetStringAsync(SecurityPage, Cancel);
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        using var crossSite = new HttpRequestMessage(HttpMethod.Post, SecurityPage) { Content = new FormUrlEncodedContent(fields) };
        crossSite.Headers.Add("Origin", "https://evil.example.test");
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var crossSiteResponse = await client.SendAsync(crossSite, Cancel);

        Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);
        Assert.Contains("That request didn't come from this page.", await TextAsync(crossSiteResponse), StringComparison.Ordinal);
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(user.Id), OldPassword, out _));
        Assert.Empty(await AuditAsync(user.Id, PasswordChange.AuditAction));
    }

    private static LdapSettings UsedDirectory(string mode) =>
        new() { Enabled = true, Mode = mode, Hosts = ["ldap://directory.example.test"], BaseDn = "dc=example,dc=test" };

    private async Task UseAsync(LdapSettings ldap, SigninSettings signin)
    {
        await _fixture.SaveAsync(LdapSettings.Section, ldap);
        await _fixture.SaveAsync(SigninSettings.Section, signin);
    }

    private async Task<string> PageAsync(User user)
    {
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        return WebUtility.HtmlDecode(await client.GetStringAsync(SecurityPage, Cancel));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string ip, string current, string next, string confirm) =>
        await SigninFixture.PostFormAsync(client, ip, SecurityPage, await client.GetStringAsync(SecurityPage, Cancel), "password-change",
            ("CurrentPassword", current), ("NewPassword", next), ("ConfirmPassword", confirm));

    private static async Task<string> TextAsync(HttpResponseMessage response)
    {
        using (response)
        {
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Cancel));
        }
    }

    private Task<List<AuditEntry>> AuditAsync(int userId, string action) =>
        _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking()
            .Where(a => a.UserId == userId && a.Action == action).ToListAsync(Cancel));
}
