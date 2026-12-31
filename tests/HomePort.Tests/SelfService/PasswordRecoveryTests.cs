using System.Net;
using System.Net.Http.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.SelfService;

/// <summary>"Forgot password?": the request page, the emailed link and the Organizr-compatible route.</summary>
public sealed partial class PasswordRecoveryTests : IClassFixture<SelfServiceFixture>
{
    private const string Password = "Old-horse-battery-1";
    private const string NewPassword = "New-staple-correct-2";
    private const string RecoverPage = "/signin/recover";

    private readonly SelfServiceFixture _fixture;

    public PasswordRecoveryTests(SelfServiceFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Unknown_local_directory_and_single_sign_on_accounts_all_get_the_same_answer()
    {
        await UseDefaultsAsync(directory: true);
        await _fixture.AddUserAsync("same-local", Password, email: "same-local@example.test");
        await _fixture.AddUserAsync("same-dir", Password, email: "same-dir@example.test", change: u => u.AuthSource = DirectoryIdentity.Provider);
        await _fixture.AddUserAsync("same-sso", null, email: "same-sso@example.test", change: u => u.AuthSource = "oidc");

        var cards = new List<string>();
        foreach (var typed in new[] { "nobody-by-this-name", "same-local", "same-dir@example.test", "same-sso" })
        {
            cards.Add(SelfServiceFixture.Card(await RequestAsync(typed, SigninFixture.NewIp())));
        }

        Assert.Contains("If an account matches", cards[0], StringComparison.Ordinal);
        Assert.All(cards, card => Assert.Equal(cards[0], card));

        var local = await _fixture.Smtp.WaitForAsync(m => m.To == "same-local@example.test");
        Assert.Equal("Reset your HomePort password", local.Subject);
        Assert.Contains($"{SelfServiceFixture.PortalUrl}/signin/reset?token=", local.Body, StringComparison.Ordinal);
        var directory = await _fixture.Smtp.WaitForAsync(m => m.To == "same-dir@example.test");
        Assert.Contains("https://reset.example.test/forgot", directory.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", directory.Body, StringComparison.Ordinal);
        var sso = await _fixture.Smtp.WaitForAsync(m => m.To == "same-sso@example.test");
        Assert.Contains("single sign-on", sso.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", sso.Body, StringComparison.Ordinal);
        var unknown = await _fixture.WaitForAuditAsync(PasswordRecovery.RequestAction + ".refused", a => a.Detail!.StartsWith("no account matched", StringComparison.Ordinal));
        Assert.Null(unknown.UserId);
        Assert.DoesNotContain("nobody-by-this-name", unknown.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reset_link_is_hashed_at_rest_works_once_signs_out_everywhere_and_keeps_two_factor()
    {
        await UseDefaultsAsync();
        var user = await _fixture.AddUserAsync("reset-once", Password, email: "reset-once@example.test");
        await _fixture.Signin.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXP", Cancel);
            return 0;
        });
        using var signedIn = await _fixture.Factory.SignedInClientAsync(user);
        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync(new Uri("/account/security", UriKind.Relative), Cancel)).StatusCode);

        await RequestAsync("reset-once@example.test", SigninFixture.NewIp());
        var token = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "reset-once@example.test")).Body);

        var stored = Assert.Single(await TokensAsync(user.Id));
        Assert.Equal(AccountTokens.Hash(token), stored.TokenHash);
        Assert.NotEqual(token, stored.TokenHash);
        Assert.True(stored.Expires - stored.Created <= TimeSpan.FromMinutes(30));

        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        var path = $"{PasswordRecovery.ResetPath}?token={token}";
        using (var get = await client.GetAsync(new Uri(path, UriKind.Relative), Cancel))
        {
            Assert.Equal("same-origin", get.Headers.GetValues("Referrer-Policy").Single());
            Assert.Contains("reset-once", SelfServiceFixture.Card(WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync(Cancel))), StringComparison.Ordinal);
        }

        // A linked sign-in survives the reset, so the page names it.
        await _fixture.Signin.WithScopeAsync(services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = "https://id.example.test", Subject = "reset-once", UserId = user.Id, Linked = DateTime.UtcNow });
            return db.SaveChangesAsync(Cancel);
        });
        var mismatch = await SelfServiceFixture.TextAsync(await ResetAsync(client, ip, path, token, NewPassword, "Something-else-3"));
        Assert.Contains("The two passwords don't match.", mismatch, StringComparison.Ordinal);
        var changed = await SelfServiceFixture.TextAsync(await ResetAsync(client, ip, path, token, NewPassword, NewPassword));
        Assert.Contains("Password changed", changed, StringComparison.Ordinal);
        Assert.Contains("Keycloak can still sign in to your account.", changed, StringComparison.Ordinal);
        var again = await SelfServiceFixture.TextAsync(await ResetAsync(client, ip, path, token, "Third-password-4", "Third-password-4"));
        Assert.Contains("This link doesn't work", again, StringComparison.Ordinal);

        var saved = await _fixture.Signin.ReloadAsync(user.Id);
        Assert.True(LocalPasswords.Verify(saved, NewPassword, out _));
        Assert.NotEqual(user.SecurityStamp, saved.SecurityStamp);
        Assert.Equal(HttpStatusCode.Redirect, (await signedIn.GetAsync(new Uri("/account/security", UriKind.Relative), Cancel)).StatusCode);
        Assert.True(await _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Sessions.Where(s => s.UserId == user.Id).AllAsync(s => s.Revoked, Cancel)));
        Assert.True(await _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<SecretStore>().ExistsAsync(PasswordSignIn.TotpSecretName(user.Id), Cancel)));
        Assert.Empty(await TokensAsync(user.Id));
        var audit = Assert.Single(await _fixture.AuditAsync(PasswordRecovery.ResetAction), a => a.UserId == user.Id);
        Assert.Contains("1 session(s) signed out", audit.Detail, StringComparison.Ordinal);
        await _fixture.Smtp.WaitForAsync(m => m.To == "reset-once@example.test" && m.Subject == "Your HomePort password was changed");

        // Two-factor sign-in still applies with the new password.
        using var login = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "reset-once"), ("password", NewPassword));
        Assert.Contains("2FA Code Needed", await login.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.DoesNotContain(_fixture.Factory.Logs.Entries, entry => entry.Message.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Expired_and_superseded_links_and_changed_accounts_do_not_work()
    {
        await UseDefaultsAsync();
        var user = await _fixture.AddUserAsync("reset-expired", Password, email: "reset-expired@example.test");
        await RequestAsync("reset-expired", SigninFixture.NewIp());
        var first = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "reset-expired@example.test")).Body);
        await RequestAsync("reset-expired", SigninFixture.NewIp());
        var second = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "reset-expired@example.test" && !m.Body.Contains(first, StringComparison.Ordinal))).Body);

        using var client = _fixture.Factory.AnonymousClient();
        Assert.Contains("This link doesn't work", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), $"{PasswordRecovery.ResetPath}?token={first}"), StringComparison.Ordinal);
        Assert.Contains("Choose a new password", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), $"{PasswordRecovery.ResetPath}?token={second}"), StringComparison.Ordinal);

        await _fixture.Factory.UpdateAsync(db => db.AccountTokens.Where(t => t.UserId == user.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.Expires, DateTime.UtcNow.AddMinutes(-1)), Cancel));
        Assert.Contains("This link doesn't work", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), $"{PasswordRecovery.ResetPath}?token={second}"), StringComparison.Ordinal);

        // A link sent before the account's email changed stops working.
        await RequestAsync("reset-expired", SigninFixture.NewIp());
        var third = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "reset-expired@example.test" && !m.Body.Contains(first, StringComparison.Ordinal) && !m.Body.Contains(second, StringComparison.Ordinal))).Body);
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, "moved@example.test"), Cancel));
        var ip = SigninFixture.NewIp();
        var refused = await SelfServiceFixture.TextAsync(await ResetAsync(client, ip, $"{PasswordRecovery.ResetPath}?token={third}", third, NewPassword, NewPassword));
        Assert.Contains("This link doesn't work", refused, StringComparison.Ordinal);
        Assert.True(LocalPasswords.Verify(await _fixture.Signin.ReloadAsync(user.Id), Password, out _));
    }

    [Fact]
    public async Task The_local_account_never_gets_a_reset_link()
    {
        await UseDefaultsAsync();
        var local = await _fixture.AddUserAsync("reset-local", Password, email: "reset-local@example.test", change: u => u.IsLocalAccount = true);
        await _fixture.Signin.WithScopeAsync(async services =>
        {
            await PasswordRecovery.ProcessAsync(services, "reset-local", "192.0.2.9", Cancel);
            return 0;
        });
        Assert.Empty(await TokensAsync(local.Id));
        Assert.DoesNotContain(_fixture.Smtp.Messages, m => m.To == "reset-local@example.test");
    }

    [Fact]
    public async Task A_principal_name_or_any_address_finds_the_account_and_the_link_goes_to_every_address_separately()
    {
        await UseDefaultsAsync();
        await _fixture.AddUserAsync("reset-upn", Password, email: "reset-upn@example.test", change: u =>
        {
            u.PrincipalName = "Reset.UPN@corp.example.test";
            u.OtherEmails = "reset-alias@example.test\nreset-old@example.test";
        });
        var unknown = SelfServiceFixture.Card(await RequestAsync("nobody-at-all@corp.example.test", SigninFixture.NewIp()));

        var seen = new List<string>();
        foreach (var typed in new[] { "reset.upn@CORP.example.test", "reset-old@example.test" })
        {
            Assert.Equal(unknown, SelfServiceFixture.Card(await RequestAsync(typed, SigninFixture.NewIp())));
            var tokens = new List<string>();
            foreach (var to in new[] { "reset-upn@example.test", "reset-alias@example.test", "reset-old@example.test" })
            {
                var mail = await _fixture.Smtp.WaitForAsync(m => m.To == to && !seen.Contains(m.To + m.Body));
                seen.Add(mail.To + mail.Body);
                Assert.Contains("\"reset-upn\"", mail.Body, StringComparison.Ordinal);
                tokens.Add(SelfServiceFixture.TokenIn(mail.Body));
            }

            Assert.Single(tokens.Distinct());
        }
    }

    [Fact]
    public async Task A_shared_address_reaches_each_account_listing_it_and_cant_crowd_out_the_account_it_names()
    {
        await UseDefaultsAsync();
        const string Shared = "reset-family@example.test";
        for (var i = 0; i < PasswordRecovery.MatchLimit + 1; i++)
        {
            await _fixture.AddUserAsync($"family-{i}", Password, change: u => u.OtherEmails = Shared);
        }

        // Made last, so only being named by the address puts it ahead.
        var owner = await _fixture.AddUserAsync("family-owner", Password, email: Shared);

        await RequestAsync(Shared, SigninFixture.NewIp());

        foreach (var name in new[] { "family-owner", "family-0", $"family-{PasswordRecovery.MatchLimit - 2}" })
        {
            await _fixture.Smtp.WaitForAsync(m => m.To == Shared && m.Body.Contains($"\"{name}\"", StringComparison.Ordinal));
        }

        Assert.Single(await TokensAsync(owner.Id));
        Assert.Equal(PasswordRecovery.MatchLimit, _fixture.Smtp.Messages.Count(m => m.To == Shared));
    }

    [Fact]
    public async Task An_account_with_only_other_addresses_recovers_and_one_refused_address_doesnt_stop_the_rest()
    {
        await UseDefaultsAsync();
        var user = await _fixture.AddUserAsync("reset-others", Password, change: u =>
            u.OtherEmails = "others-bad@example.test\nothers-a@example.test\nothers-b@example.test");
        _fixture.Smtp.RefuseRecipient = to => to == "others-bad@example.test";
        try
        {
            await RequestAsync("reset-others", SigninFixture.NewIp());

            var token = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "others-a@example.test")).Body);
            await _fixture.Smtp.WaitForAsync(m => m.To == "others-b@example.test");
            await _fixture.WaitForAuditAsync(PasswordRecovery.RequestAction + ".error", a => a.UserId == user.Id && a.Detail!.StartsWith("1 of 3 emails", StringComparison.Ordinal));
            using var client = _fixture.Factory.AnonymousClient();
            var changed = await SelfServiceFixture.TextAsync(await ResetAsync(client, SigninFixture.NewIp(), $"{PasswordRecovery.ResetPath}?token={token}", token, NewPassword, NewPassword));
            Assert.Contains("Password changed", changed, StringComparison.Ordinal);
            await _fixture.Smtp.WaitForAsync(m => m.To == "others-b@example.test" && m.Subject == "Your HomePort password was changed");
        }
        finally
        {
            _fixture.Smtp.RefuseRecipient = null;
        }
    }

    [Fact]
    public async Task An_address_taken_off_while_a_request_is_handled_gets_no_link()
    {
        await UseDefaultsAsync();
        const string Shared = "reset-removed@example.test";
        await _fixture.AddUserAsync("removed-first", Password, email: "removed-first@example.test", change: u => u.OtherEmails = Shared);
        var second = await _fixture.AddUserAsync("removed-second", Password, email: "removed-second@example.test", change: u => u.OtherEmails = Shared);
        // Both accounts are found before either is emailed; the second loses the address while the first is being sent.
        _fixture.Smtp.RefuseRecipient = to =>
        {
            if (to == "removed-first@example.test")
            {
                _fixture.Factory.UpdateAsync(async db =>
                {
                    (await db.Users.SingleAsync(u => u.Id == second.Id)).OtherEmails = null;
                    await db.SaveChangesAsync();
                }).GetAwaiter().GetResult();
            }

            return false;
        };
        try
        {
            await RequestAsync(Shared, SigninFixture.NewIp());

            await _fixture.Smtp.WaitForAsync(m => m.To == "removed-second@example.test");
            await _fixture.Smtp.WaitForAsync(m => m.To == Shared && m.Body.Contains("\"removed-first\"", StringComparison.Ordinal));
            // The second account's copies, if any, go out before this one queued after them.
            await _fixture.AddUserAsync("removed-marker", Password, change: u => u.OtherEmails = "removed-a@example.test\nremoved-b@example.test");
            await RequestAsync("removed-marker", SigninFixture.NewIp());
            await _fixture.Smtp.WaitForAsync(m => m.To == "removed-b@example.test");
            Assert.DoesNotContain(_fixture.Smtp.Messages, m => m.To == Shared && m.Body.Contains("\"removed-second\"", StringComparison.Ordinal));
        }
        finally
        {
            _fixture.Smtp.RefuseRecipient = null;
        }
    }

    [Fact]
    public async Task Changing_your_own_other_addresses_tells_the_addresses_known_before()
    {
        await UseDefaultsAsync();
        var user = await _fixture.AddUserAsync("notice-me", Password, email: "notice-me@example.test", change: u => u.OtherEmails = "notice-old@example.test");
        using var client = await _fixture.Factory.SignedInClientAsync(user);

        using var saved = await SelfServiceFixture.PostPageAsync(client, SigninFixture.NewIp(), "/account", "profile-details",
            [("OtherEmails", "notice-new@example.test"), ("CurrentPassword", Password)]);

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        foreach (var to in new[] { "notice-me@example.test", "notice-old@example.test" })
        {
            await _fixture.Smtp.WaitForAsync(m => m.To == to && m.Subject == "Your HomePort email addresses were changed");
        }

        Assert.DoesNotContain(_fixture.Smtp.Messages, m => m.To == "notice-new@example.test");
    }

    [Fact]
    public async Task Requests_are_limited_per_address_and_emails_per_account()
    {
        await UseDefaultsAsync();
        var user = await _fixture.AddUserAsync("reset-limits", Password, email: "reset-limits@example.test");
        var ip = SigninFixture.NewIp();
        for (var i = 0; i < PasswordRecovery.RequestsPerAddress; i++)
        {
            Assert.Contains("If an account matches", await RequestAsync($"someone-{i}", ip), StringComparison.Ordinal);
        }

        Assert.Contains("That's a lot of requests", await RequestAsync("someone-else", ip), StringComparison.Ordinal);

        for (var i = 0; i <= PasswordRecovery.EmailsPerAccount; i++)
        {
            await RequestAsync("reset-limits", SigninFixture.NewIp());
        }

        await _fixture.WaitForAuditAsync(PasswordRecovery.RequestAction + ".refused", a => a.UserId == user.Id && a.Detail!.Contains("too many", StringComparison.Ordinal));
        Assert.Equal(PasswordRecovery.EmailsPerAccount, _fixture.Smtp.Messages.Count(m => m.To == "reset-limits@example.test"));
    }

    [Fact]
    public async Task Bad_links_are_limited_per_address_and_audited()
    {
        await UseDefaultsAsync();
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        for (var i = 0; i < PasswordRecovery.BadLinksPerAddress; i++)
        {
            Assert.Contains("This link doesn't work", await SelfServiceFixture.TextAsync(await ResetAsync(client, ip, PasswordRecovery.ResetPath, $"made-up-{i}", NewPassword, NewPassword)), StringComparison.Ordinal);
        }

        Assert.Contains("That's a lot of attempts", await SelfServiceFixture.TextAsync(await ResetAsync(client, ip, PasswordRecovery.ResetPath, "made-up", NewPassword, NewPassword)), StringComparison.Ordinal);
        Assert.True((await _fixture.AuditAsync(PasswordRecovery.ResetAction + ".rejected")).Count >= PasswordRecovery.BadLinksPerAddress);
    }

    [Fact]
    public async Task Opening_bad_links_counts_toward_the_same_limit_and_is_audited()
    {
        await UseDefaultsAsync();
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        for (var i = 0; i < PasswordRecovery.BadLinksPerAddress; i++)
        {
            Assert.Contains("This link doesn't work", await SelfServiceFixture.GetPageAsync(client, ip, $"{PasswordRecovery.ResetPath}?token=opened-{i}"), StringComparison.Ordinal);
        }

        Assert.Contains("That's a lot of attempts", await SelfServiceFixture.GetPageAsync(client, ip, $"{PasswordRecovery.ResetPath}?token=opened-x"), StringComparison.Ordinal);
        Assert.Contains("That's a lot of attempts", await SelfServiceFixture.TextAsync(await ResetAsync(client, ip, PasswordRecovery.ResetPath, "made-up", NewPassword, NewPassword)), StringComparison.Ordinal);
        Assert.True((await _fixture.AuditAsync(PasswordRecovery.ResetAction + ".rejected")).Count(a => a.Detail!.Contains("(opened)", StringComparison.Ordinal) && a.Detail.EndsWith($"ip={ip}", StringComparison.Ordinal))
            == PasswordRecovery.BadLinksPerAddress);
    }

    [Fact]
    public async Task A_cross_site_form_post_cant_test_links_without_being_counted()
    {
        await UseDefaultsAsync();
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        var html = await SelfServiceFixture.GetPageAsync(client, ip, RecoverPage);
        var antiforgery = AntiforgeryValue().Match(html).Groups[1].Value;
        for (var i = 0; i < PasswordRecovery.BadLinksPerAddress; i++)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(PasswordRecovery.ResetPath, UriKind.Relative))
            {
                Content = new FormUrlEncodedContent([new("_handler", "reset"), new("__RequestVerificationToken", antiforgery), new("Token", $"cross-{i}"),
                    new("NewPassword", NewPassword), new("ConfirmPassword", NewPassword)]),
            };
            post.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
            post.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var response = await client.SendAsync(post, Cancel);
            Assert.Contains("This link doesn't work", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Cancel)), StringComparison.Ordinal);
        }

        Assert.Contains("That's a lot of attempts", await SelfServiceFixture.GetPageAsync(client, ip, $"{PasswordRecovery.ResetPath}?token=after"), StringComparison.Ordinal);
    }

    [System.Text.RegularExpressions.GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial System.Text.RegularExpressions.Regex AntiforgeryValue();

    [Fact]
    public async Task Another_sites_images_pointing_at_bad_links_dont_use_up_the_visitors_limit()
    {
        await UseDefaultsAsync();
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        for (var i = 0; i <= PasswordRecovery.BadLinksPerAddress; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{PasswordRecovery.ResetPath}?token=img-{i}", UriKind.Relative));
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
            request.Headers.Add("Sec-Fetch-Dest", "image");
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var response = await client.SendAsync(request, Cancel);
        }

        Assert.Contains("This link doesn't work", await SelfServiceFixture.GetPageAsync(client, ip, $"{PasswordRecovery.ResetPath}?token=opened"), StringComparison.Ordinal);
        Assert.DoesNotContain(await _fixture.AuditAsync(PasswordRecovery.ResetAction + ".rejected"), a => a.Detail!.EndsWith($"ip={ip}", StringComparison.Ordinal) && a.Detail.Contains("img", StringComparison.Ordinal));
        Assert.Single(await _fixture.AuditAsync(PasswordRecovery.ResetAction + ".rejected"), a => a.Detail!.EndsWith($"ip={ip}", StringComparison.Ordinal));

        // Nor can such a request tell a good link from a bad one without being counted: it isn't looked up at all.
        await _fixture.AddUserAsync("reset-probe", Password, email: "reset-probe@example.test");
        await RequestAsync("reset-probe@example.test", SigninFixture.NewIp());
        var token = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "reset-probe@example.test")).Body);
        using var probe = new HttpRequestMessage(HttpMethod.Get, new Uri($"{PasswordRecovery.ResetPath}?token={token}", UriKind.Relative));
        probe.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        probe.Headers.Add("Sec-Fetch-Dest", "image");
        using var probed = await client.SendAsync(probe, Cancel);
        Assert.DoesNotContain("reset-probe", await probed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Contains("reset-probe", await SelfServiceFixture.GetPageAsync(client, ip, $"{PasswordRecovery.ResetPath}?token={token}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changing_the_email_away_and_back_does_not_revive_a_link()
    {
        await UseDefaultsAsync();
        var user = await _fixture.AddUserAsync("reset-aba", Password, email: "reset-aba@example.test");
        var admin = await _fixture.AddUserAsync("reset-aba-admin", Password, GroupLevels.Admin);
        using var adminClient = await _fixture.Factory.SignedInClientAsync(admin);
        await RequestAsync("reset-aba", SigninFixture.NewIp());
        var token = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "reset-aba@example.test")).Body);

        foreach (var email in new[] { "elsewhere@example.test", "reset-aba@example.test" })
        {
            using var put = await adminClient.PutAsJsonAsync(new Uri($"/api/v2/users/{user.Id}", UriKind.Relative), new { email }, Cancel);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }

        Assert.Empty(await TokensAsync(user.Id));
        using var client = _fixture.Factory.AnonymousClient();
        Assert.Contains("This link doesn't work", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), $"{PasswordRecovery.ResetPath}?token={token}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admins_are_told_to_ask_another_admin_unless_allowed()
    {
        await UseDefaultsAsync();
        await _fixture.AddUserAsync("reset-admin", Password, GroupLevels.Admin, email: "reset-admin@example.test");

        await RequestAsync("reset-admin", SigninFixture.NewIp());

        var mail = await _fixture.Smtp.WaitForAsync(m => m.To == "reset-admin@example.test");
        Assert.Contains("can't be reset by email", mail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_compat_route_answers_the_same_for_every_address_and_says_when_email_is_off()
    {
        await UseDefaultsAsync();
        await _fixture.AddUserAsync("reset-compat", Password, email: "reset-compat@example.test");
        using var client = _fixture.Factory.AnonymousClient();

        var known = await CompatAsync(client, "reset-compat@example.test");
        var unknown = await CompatAsync(client, "nobody@example.test");
        var missing = await CompatAsync(client, null);
        // The email is sent in the background, which reads the settings again: it has to arrive before recovery is
        // switched off, or the background job may rightly send nothing.
        await _fixture.Smtp.WaitForAsync(m => m.To == "reset-compat@example.test");
        await _fixture.UseSelfServiceAsync(new SelfServiceSettings { RecoveryEnabled = false });
        var off = await CompatAsync(client, "reset-compat@example.test");

        Assert.Equal((HttpStatusCode.OK, unknown.Body), known);
        Assert.Contains(RecoveryCompatMessage, known.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, off.Status);
        Assert.Contains("Email functionality is not enabled", off.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sign_in_page_links_to_the_reset_page_only_while_reset_by_email_works()
    {
        using var client = _fixture.Factory.AnonymousClient();
        await UseDefaultsAsync();
        Assert.Contains("href=\"/signin/recover\"", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), AuthSetup.SignInPath), StringComparison.Ordinal);
        Assert.Contains("https://reset.example.test/forgot", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), RecoverPage), StringComparison.Ordinal);

        await _fixture.UseSelfServiceAsync(new SelfServiceSettings { RecoveryEnabled = false });
        var page = await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), AuthSetup.SignInPath);
        Assert.DoesNotContain("href=\"/signin/recover\"", page, StringComparison.Ordinal);
        Assert.Contains("href=\"https://reset.example.test/forgot\"", page, StringComparison.Ordinal);
        Assert.Contains("isn't available here", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), RecoverPage), StringComparison.Ordinal);
    }

    private const string RecoveryCompatMessage = HomePort.Web.Compat.RecoveryCompatEndpoints.Sent;

    [Fact]
    public async Task Without_a_reset_link_directory_accounts_are_sent_to_the_password_portal()
    {
        await UseDefaultsAsync(directory: true);
        var portal = new PasswordPortalSettings { Url = "https://ship.example.test" };
        portal.UseShipPaths();
        await _fixture.UseSelfServiceAsync(new SelfServiceSettings { PasswordPortal = portal });
        await _fixture.Signin.SaveAsync(SigninSettings.Section, new SigninSettings());
        await _fixture.AddUserAsync("portal-dir", Password, email: "portal-dir@example.test", change: u => u.AuthSource = DirectoryIdentity.Provider);
        await _fixture.AddUserAsync("portal-sso", null, email: "portal-sso@example.test", change: u => u.AuthSource = "oidc");

        await RequestAsync("portal-dir", SigninFixture.NewIp());
        await RequestAsync("portal-sso", SigninFixture.NewIp());

        Assert.Contains("You can reset it here: https://ship.example.test/forgot", (await _fixture.Smtp.WaitForAsync(m => m.To == "portal-dir@example.test")).Body, StringComparison.Ordinal);
        // Single sign-on passwords aren't the directory's: only an explicit link goes to them.
        Assert.DoesNotContain("ship.example.test", (await _fixture.Smtp.WaitForAsync(m => m.To == "portal-sso@example.test")).Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "https://ship.example.test/forgot?dock_standalone=1")]
    [InlineData(false, "https://ship.example.test/forgot")]
    public async Task The_managed_elsewhere_mail_opens_a_docked_app_outside_its_tab(bool docked, string expected)
    {
        await UseDefaultsAsync(directory: true);
        await _fixture.Signin.SaveAsync(SigninSettings.Section, new SigninSettings { ResetUrl = "https://ship.example.test/forgot" });
        await _fixture.Signin.SaveAsync(DockApps.Section, docked ? new DockApps { Apps = { [1] = new() { Origin = "https://ship.example.test" } } } : new DockApps());
        var name = docked ? "docked-mail" : "plain-mail";
        await _fixture.AddUserAsync($"{name}-dir", Password, email: $"{name}-dir@example.test", change: u => u.AuthSource = DirectoryIdentity.Provider);
        await _fixture.AddUserAsync($"{name}-sso", null, email: $"{name}-sso@example.test", change: u => u.AuthSource = "oidc");
        try
        {
            await RequestAsync($"{name}-dir", SigninFixture.NewIp());
            await RequestAsync($"{name}-sso", SigninFixture.NewIp());

            foreach (var to in new[] { $"{name}-dir@example.test", $"{name}-sso@example.test" })
            {
                var lines = (await _fixture.Smtp.WaitForAsync(m => m.To == to)).Body.Split(['\r', '\n', ' ']);
                Assert.Contains(expected, lines.Select(word => word.TrimEnd('.')));
            }
        }
        finally
        {
            await _fixture.Signin.SaveAsync(DockApps.Section, new DockApps());
        }
    }

    [Fact]
    public async Task Another_site_cannot_send_recovery_mail_through_a_visitors_browser()
    {
        await UseDefaultsAsync();
        using var client = _fixture.Factory.AnonymousClient();

        var (status, _) = await CompatAsync(client, "nobody@example.test", fetchSite: "cross-site");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    private async Task UseDefaultsAsync(bool directory = false)
    {
        await _fixture.UseMailAsync();
        await _fixture.UseSelfServiceAsync(new SelfServiceSettings());
        await _fixture.Signin.SaveAsync(SigninSettings.Section, new SigninSettings { ResetUrl = "https://reset.example.test/forgot" });
        await _fixture.Signin.SaveAsync(LdapSettings.Section, directory
            ? new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldap://directory.example.test"], BaseDn = "dc=example,dc=test" }
            : new LdapSettings());
    }

    private async Task<string> RequestAsync(string typed, string ip)
    {
        using var client = _fixture.Factory.AnonymousClient();
        return await SelfServiceFixture.TextAsync(await SelfServiceFixture.PostPageAsync(client, ip, RecoverPage, "recover", [("Identifier", typed)]));
    }

    private static Task<HttpResponseMessage> ResetAsync(HttpClient client, string ip, string path, string token, string next, string confirm) =>
        SelfServiceFixture.PostPageAsync(client, ip, path, "reset", [("Token", token), ("NewPassword", next), ("ConfirmPassword", confirm)], formPage: RecoverPage);

    private static async Task<(HttpStatusCode Status, string Body)> CompatAsync(HttpClient client, string? email, string? fetchSite = null)
    {
        using var content = JsonContent.Create(email is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["email"] = email });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/users/recover", UriKind.Relative)) { Content = content };
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, SigninFixture.NewIp());
        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        using var response = await client.SendAsync(request, Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    private Task<List<AccountToken>> TokensAsync(int userId) =>
        _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AccountTokens.AsNoTracking().Where(t => t.UserId == userId).ToListAsync(Cancel));
}
