using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Tests.SelfService;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Mail;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>The account page's "Linked sign-ins": people link and unlink their own once they've confirmed it's them.</summary>
public sealed partial class AccountLinkTests : IDisposable
{
    private const string Totp32 = "JBSWY3DPEHPK3PXP";
    private const string Page = "/account/security";
    private const string Password = "Correct-horse-1";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Someone_links_a_sign_in_hears_about_it_and_unlinks_it_again()
    {
        await using var smtp = new FakeSmtpServer();
        await SendMailToAsync(smtp);
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);
        Assert.Contains("Link my account", await PageAsync(client), StringComparison.Ordinal);

        using var found = await AnswerAsync(client);

        // Nothing is linked before the last click, which names the account it found.
        var review = await PageAsync(client, found.Headers.Location!.OriginalString);
        Assert.Contains("You signed in to Keycloak as <strong>alice</strong> (alice@example.test).", review, StringComparison.Ordinal);
        Assert.Empty(await LinksAsync());

        using var done = await SaveAsync(client, found.Headers.Location);
        Assert.Equal(Page + "?signin=linked&provider=keycloak#sign-ins", done.Headers.Location!.OriginalString);
        Assert.Equal([(user.Id, "keycloak")], await LinksAsync());
        Assert.Contains("is linked. You can sign in with it from now on.", await PageAsync(client, done.Headers.Location.OriginalString), StringComparison.Ordinal);
        Assert.Equal("Linked keycloak", await DetailAsync(OidcAccounts.LinkAction));
        var mail = await smtp.WaitForAsync(m => m.To.Contains("bob@example.test", StringComparison.Ordinal));
        Assert.Equal("A sign-in was linked to your HomePort account", mail.Subject);
        Assert.Contains("Keycloak", mail.Body, StringComparison.Ordinal);

        // The same click again links nothing twice.
        using var again = await SaveAsync(client, found.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Single(await LinksAsync());

        using var unlinked = await PostAsync(client, AccountLinkEndpoints.UnlinkPath, password: Password);
        Assert.Equal(Page + "?signin=unlinked&provider=keycloak#sign-ins", unlinked.Headers.Location!.OriginalString);
        Assert.Empty(await LinksAsync());
        Assert.Equal($"User {user.Id} 'bob': keycloak", await DetailAsync("user.links-removed"));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("not-the-password", "&problem=password")]
    public async Task Without_the_right_password_nothing_starts_and_nothing_is_unlinked(string? password, string problem)
    {
        await _test.ConfigureAsync();
        // Turning off the second factor for sensitive actions doesn't turn this off.
        await _test.NoSecondFactorAsync();
        var user = await AddBobAsync();
        await LinkInDatabaseAsync(user, "synology", "sub-bob");
        using var client = await _test.SignedInClientAsync(user);

        using var link = await PostAsync(client, AccountLinkEndpoints.LinkPath, password: password);
        Assert.Equal($"{Page}?signin=link&provider=keycloak{problem}#sign-ins", link.Headers.Location!.OriginalString);
        Assert.Contains("id=\"sign-ins-password\"", await PageAsync(client, link.Headers.Location.OriginalString), StringComparison.Ordinal);

        using var unlink = await PostAsync(client, AccountLinkEndpoints.UnlinkPath, "synology", password: password);
        Assert.Equal($"{Page}?signin=unlink&provider=synology{problem}#sign-ins", unlink.Headers.Location!.OriginalString);
        Assert.Equal([(user.Id, "synology")], await LinksAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_password_change_before_the_link_is_saved_ends_it(bool answered)
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);
        var authorize = await StartAsync(client);
        using var found = answered ? await AnswerAsync(client, authorize) : null;

        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "changed"), Ct));
        using var end = answered ? await SaveAsync(client, found!.Headers.Location!) : await AnswerAsync(client, authorize);

        Assert.Equal(HttpStatusCode.OK, end.StatusCode);
        Assert.Contains("nothing was linked", WebUtility.HtmlDecode(await end.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Empty(await LinksAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_connection_before_the_link_is_saved_ends_it(bool answered)
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);
        var authorize = await StartAsync(client);
        using var found = answered ? await AnswerAsync(client, authorize) : null;

        await _test.ConfigureAsync(provider: p => p.ConnectionChanged = _test.Time.GetUtcNow().UtcDateTime);
        using var end = answered ? await SaveAsync(client, found!.Headers.Location!) : await AnswerAsync(client, authorize);

        Assert.Equal(HttpStatusCode.OK, end.StatusCode);
        Assert.Contains("The settings for this sign-in changed", WebUtility.HtmlDecode(await end.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Empty(await LinksAsync());
    }

    [Fact]
    public async Task Another_session_of_the_same_account_cant_finish_the_link()
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);
        using var other = await _test.SignedInClientAsync(user);
        using var found = await AnswerAsync(client);

        Assert.DoesNotContain("Link this account", await PageAsync(other, found.Headers.Location!.OriginalString), StringComparison.Ordinal);
        using var saved = await SaveAsync(other, found.Headers.Location);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Empty(await LinksAsync());
    }

    [Fact]
    public async Task Someone_with_only_single_sign_on_confirms_with_a_fresh_sign_in_there()
    {
        await _test.ConfigureAsync("synology");
        await _test.ConfigureAsync();
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        await LinkInDatabaseAsync(user, "synology", "sub-bob");
        using var client = await _test.SignedInClientAsync(user);
        var page = await PageAsync(client, Page + "?signin=link&provider=keycloak");
        Assert.DoesNotContain("sign-ins-password", page, StringComparison.Ordinal);
        Assert.Contains("Confirm with Synology", page, StringComparison.Ordinal);

        // Somebody else's account there proves nothing.
        using (var wrong = await ConfirmAsync(client, "synology", "sub-alice"))
        {
            Assert.Contains("confirm=account", wrong.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        using (var refused = await PostAsync(client, AccountLinkEndpoints.LinkPath))
        {
            Assert.Contains("signin=link", refused.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        using (var confirmed = await ConfirmAsync(client, "synology", "sub-bob"))
        {
            Assert.Contains("You're confirmed.", await PageAsync(client, confirmed.Headers.Location!.OriginalString), StringComparison.Ordinal);
        }

        // It's remembered as a sign-in without a second step, so it never does where one is needed.
        Assert.StartsWith("sso:synology#", await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.ConfirmedProvider).SingleAsync(Ct)), StringComparison.Ordinal);
        _test.Idp.Claims = FakeIdp.Person("sub-new", "bob", "bob@example.test");
        using var found = await AnswerAsync(client);
        using var done = await SaveAsync(client, found.Headers.Location!);
        Assert.Equal(2, (await LinksAsync()).Count);

        // Once: the next one asks again. What was linked in this session doesn't confirm anything in it.
        var next = await PageAsync(client, Page + "?signin=unlink&provider=keycloak");
        Assert.Contains("Confirm with Synology", next, StringComparison.Ordinal);
        Assert.DoesNotContain("Confirm with Keycloak", next, StringComparison.Ordinal);
        using var unlink = await PostAsync(client, AccountLinkEndpoints.UnlinkPath);
        Assert.Contains("signin=unlink&", unlink.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(2, (await LinksAsync()).Count);
    }

    [Fact]
    public async Task The_sign_in_being_linked_cant_confirm_its_own_link()
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);

        using var start = await client.GetAsync(new Uri("/oidc/keycloak/confirm?rd=%2Faccount%2Fsecurity&signins=1", UriKind.Relative), Ct);

        Assert.Contains("confirm=unavailable", start.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_confirmation_starts_one_link_also_with_clicks_at_the_same_moment()
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);
        var token = await TokenAsync(client);
        var session = await _test.WithDbAsync(db => db.Sessions.Select(s => s.Id).SingleAsync(Ct));
        Confirmed.WithPassword(_test.App.Services, session, await _test.StampAsync(user.Id), forOwn: true);

        var clicks = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await client.PostAsync(new Uri(AccountLinkEndpoints.LinkPath, UriKind.Relative),
                new FormUrlEncodedContent([new("__RequestVerificationToken", token), new("provider", "keycloak")]), Ct);
            return response.StatusCode;
        }));

        Assert.Single(clicks, HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("1", "/admin/oidc")]
    [InlineData("people", "/admin/oidc/ship/people")]
    [InlineData("https://example.com", "/account/security?signin=linked&provider=keycloak#sign-ins")]
    public async Task It_goes_back_to_the_admin_page_it_came_from_and_nowhere_else(string from, string to)
    {
        await _test.ConfigureAsync();
        using var client = await _test.SignedInClientAsync(await AddBobAsync());
        using var posted = await client.PostAsync(new Uri(AccountLinkEndpoints.LinkPath, UriKind.Relative), new FormUrlEncodedContent(
            [new("__RequestVerificationToken", await TokenAsync(client)), new("provider", "keycloak"), new("password", Password), new("admin", from)]), Ct);
        var next = WebUtility.HtmlDecode(Refresh().Match(await posted.Content.ReadAsStringAsync(Ct)).Groups[1].Value);
        using var link = await client.GetAsync(new Uri(next, UriKind.Relative), Ct);
        using var found = await AnswerAsync(client, link.Headers.Location);

        using var done = await SaveAsync(client, found.Headers.Location!);

        Assert.Equal(to, done.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Someone_with_nothing_to_confirm_with_needs_to_have_just_signed_in()
    {
        await _test.ConfigureAsync();
        // As with Plex: no password, no code and no single sign-on.
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);

        _test.Time.Offset = TimeSpan.FromMinutes(11);
        using (var late = await PostAsync(client, AccountLinkEndpoints.LinkPath))
        {
            Assert.Contains("sign out, sign in again", await PageAsync(client, late.Headers.Location!.OriginalString), StringComparison.Ordinal);
        }

        using var fresh = await _test.SignedInClientAsync(user);
        await _test.WithDbAsync(db => db.Sessions.OrderByDescending(s => s.Created).Take(1).ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, _test.Time.GetUtcNow().UtcDateTime), Ct));
        using var found = await AnswerAsync(fresh);
        using var done = await SaveAsync(fresh, found.Headers.Location!);
        Assert.Equal([(user.Id, "keycloak")], await LinksAsync());
    }

    [Fact]
    public async Task Both_forms_need_the_pages_token_and_a_provider_that_is_on()
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);

        foreach (var path in new[] { AccountLinkEndpoints.LinkPath, AccountLinkEndpoints.SavePath, AccountLinkEndpoints.UnlinkPath })
        {
            using var forged = await client.PostAsync(new Uri(path, UriKind.Relative), new FormUrlEncodedContent([new("provider", "keycloak"), new("password", Password)]), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        }

        using var off = await PostAsync(client, AccountLinkEndpoints.LinkPath, "google", password: Password);
        Assert.Contains("signin=unavailable", off.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_only_way_to_sign_in_cant_be_unlinked()
    {
        await _test.ConfigureAsync();
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        await LinkInDatabaseAsync(user, "keycloak", "sub-bob");
        using var client = await _test.SignedInClientAsync(user);
        using var confirmed = await ConfirmAsync(client, "keycloak", "sub-bob", AccountLinkEndpoints.AskUnlink);

        using var refused = await PostAsync(client, AccountLinkEndpoints.UnlinkPath);

        Assert.Single(await LinksAsync());
        Assert.Contains("is your only way to sign in, so it stays linked. Set a password or link another sign-in first.",
            await PageAsync(client, refused.Headers.Location!.OriginalString), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unlinking_only_touches_your_own_link_an_admins_too()
    {
        await _test.ConfigureAsync();
        var bob = await _test.AddUserAsync("bob", GroupLevels.User);
        await LinkInDatabaseAsync(bob, "keycloak", "sub-bob");
        var ann = await _test.AddUserAsync("ann", GroupLevels.Admin, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        using var client = await _test.SignedInClientAsync(ann);

        using var response = await PostAsync(client, AccountLinkEndpoints.UnlinkPath, password: Password);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal([(bob.Id, "keycloak")], await LinksAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unlinking_ends_the_sessions_made_with_that_sign_in(bool madeWithIt)
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        await LinkInDatabaseAsync(user, "keycloak", "sub-bob");
        using var client = await _test.SignedInClientAsync(user);
        using var elsewhere = await _test.SignedInClientAsync(user);
        using var otherWay = await _test.SignedInClientAsync(user);
        var ids = await _test.WithDbAsync(db => db.Sessions.OrderBy(s => s.Created).Select(s => s.Id).ToListAsync(Ct));
        var withIt = madeWithIt ? ids.Take(2).ToList() : [ids[1]];
        await _test.WithDbAsync(db => db.Sessions.Where(s => withIt.Contains(s.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Method, "oidc:keycloak"), Ct));

        Assert.Contains(madeWithIt ? "here, so you'll be signed out, and in 1 other session too." : "The other session that signed in with it is signed out. This one stays.",
            await PageAsync(client, Page + "?signin=unlink&provider=keycloak"), StringComparison.Ordinal);
        using var response = await PostAsync(client, AccountLinkEndpoints.UnlinkPath, password: Password);

        Assert.Empty(await LinksAsync());
        Assert.Equal(withIt.Order(), (await _test.WithDbAsync(db => db.Sessions.Where(s => s.Revoked).Select(s => s.Id).ToListAsync(Ct))).Order());
        using var ended = await elsewhere.GetAsync(new Uri(Page, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, ended.StatusCode);
        using var kept = await otherWay.GetAsync(new Uri(Page, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
    }

    [Fact]
    public async Task Someone_with_a_code_confirms_with_it_and_not_with_the_password()
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), Totp32, Ct);
        }

        using var client = await _test.SignedInClientAsync(user);
        using var asked = await PostAsync(client, AccountLinkEndpoints.LinkPath, password: Password);
        Assert.Contains("signin=link&provider=keycloak", asked.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var page = await PageAsync(client, asked.Headers.Location.OriginalString);
        Assert.Contains("id=\"sign-ins-code\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"sign-ins-password\"", page, StringComparison.Ordinal);

        using var wrong = await PostAsync(client, AccountLinkEndpoints.LinkPath, code: "000000x");
        Assert.Contains("problem=code", wrong.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Contains("That code didn't work.", await PageAsync(client, wrong.Headers.Location.OriginalString), StringComparison.Ordinal);

        var authorize = await StartAsync(client, code: Totp.Code(Totp32, Totp.StepAt(DateTimeOffset.UtcNow)));
        using var found = await AnswerAsync(client, authorize);
        using var done = await SaveAsync(client, found.Headers.Location!);
        Assert.Equal([(user.Id, "keycloak")], await LinksAsync());
    }

    [Fact]
    public async Task An_admin_whose_single_sign_on_confirms_sensitive_actions_needs_its_second_step()
    {
        await _test.ConfigureAsync("synology", provider: p => p.TrustProviderTwoFactor = true);
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("ann", GroupLevels.Admin, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await LinkInDatabaseAsync(admin, "synology", "sub-ann");
        using var client = await _test.SignedInClientAsync(admin);

        using (var password = await PostAsync(client, AccountLinkEndpoints.LinkPath, password: Password))
        {
            Assert.DoesNotContain("sign-ins-password", await PageAsync(client, password.Headers.Location!.OriginalString), StringComparison.Ordinal);
        }

        using (var oneStep = await ConfirmAsync(client, "synology", "sub-ann"))
        {
            Assert.Contains("confirm=mfa", oneStep.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        using (var twoSteps = await ConfirmAsync(client, "synology", "sub-ann", amr: ["pwd", "mfa"]))
        {
            Assert.DoesNotContain("confirm=", twoSteps.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        await StartAsync(client, password: null);
    }

    [Fact]
    public async Task Confirming_an_admins_change_doesnt_count_for_a_link_but_the_other_way_round_it_does()
    {
        await _test.ConfigureAsync("synology", provider: p => p.TrustProviderTwoFactor = true);
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("ann", GroupLevels.Admin, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await LinkInDatabaseAsync(admin, "synology", "sub-ann");
        string[] twoSteps = ["pwd", "mfa"];

        // To link: it was the person, so the hours begin too.
        using (var client = await _test.SignedInClientAsync(admin))
        {
            using var confirmed = await ConfirmAsync(client, "synology", "sub-ann", amr: twoSteps);
            Assert.Contains("You're confirmed.", await PageAsync(client, confirmed.Headers.Location!.OriginalString), StringComparison.Ordinal);
            Assert.True(await CountsAsync());
        }

        await _test.WithDbAsync(db => db.Sessions.ExecuteDeleteAsync(Ct));

        // A sensitive action: that's confirmed, and linking or unlinking still asks.
        using (var client = await _test.SignedInClientAsync(admin))
        {
            using var confirmed = await ConfirmAsync(client, "synology", "sub-ann", amr: twoSteps, rd: OidcConfirm.DoneUrl(string.Empty, "synology", "a1"), signIns: false);
            Assert.Contains("confirm=ok", confirmed.Headers.Location!.OriginalString, StringComparison.Ordinal);
            Assert.True(await CountsAsync());
            Assert.DoesNotContain("You're confirmed.", await PageAsync(client, Page + "?signin=link&provider=keycloak"), StringComparison.Ordinal);
            foreach (var path in new[] { AccountLinkEndpoints.LinkPath, AccountLinkEndpoints.UnlinkPath })
            {
                using var asked = await PostAsync(client, path, provider: path == AccountLinkEndpoints.UnlinkPath ? "synology" : "keycloak");
                Assert.Contains(path == AccountLinkEndpoints.UnlinkPath ? "signin=unlink" : "signin=link", asked.Headers.Location!.OriginalString, StringComparison.Ordinal);
            }
        }

        Assert.Single(await LinksAsync());

        async Task<bool> CountsAsync()
        {
            var session = await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == admin.Id).Select(s => s.Id).SingleAsync(Ct));
            await using var scope = _test.App.Services.CreateAsyncScope();
            var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, session));
            return await SignInProof.RequireAndKeepAsync(call, ConfirmGroup.SignIn, null, "test-code", Ct, ConfirmNeed.SecondStep) is null;
        }
    }

    [Fact]
    public async Task A_confirmation_whose_cookie_is_gone_goes_back_to_where_it_started()
    {
        await _test.ConfigureAsync("synology", provider: p => p.TrustProviderTwoFactor = true);
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("ann", GroupLevels.Admin);
        await LinkInDatabaseAsync(admin, "synology", "sub-ann");
        using var client = await _test.SignedInClientAsync(admin);

        foreach (var signIns in new[] { true, false })
        {
            using var start = await client.GetAsync(new Uri("/oidc/synology/confirm?rd=/account/security" + (signIns ? "&signins=1" : null), UriKind.Relative), Ct);
            using (await CallbackAsync(client, start.Headers.Location!, "error=access_denied", "synology"))
            {
            }

            using var again = await CallbackAsync(client, start.Headers.Location!, "error=access_denied", "synology");
            var back = again.Headers.Location!.OriginalString;
            Assert.StartsWith(signIns ? "/account/security?confirm=failed" : "/oidc/confirmed?", back, StringComparison.Ordinal);
            if (signIns)
            {
                Assert.Contains("id=\"sign-ins-warning\"", await PageAsync(client, back), StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData(null, "select_account")]
    [InlineData("login", "login")]
    [InlineData("consent", null)]
    public async Task The_provider_is_asked_which_account_to_use(string? supported, string? prompt)
    {
        if (supported is not null)
        {
            _test.Idp.Discovery["prompt_values_supported"] = new[] { supported };
        }

        await _test.ConfigureAsync();
        using var client = await _test.SignedInClientAsync(await AddBobAsync());

        var authorize = QueryHelpers.ParseQuery((await StartAsync(client)).Query);

        Assert.Equal(prompt, authorize.TryGetValue("prompt", out var sent) ? sent.ToString() : null);
    }

    [Fact]
    public async Task A_provider_that_refuses_the_prompt_is_asked_once_more_without_it()
    {
        await _test.ConfigureAsync();
        using var client = await _test.SignedInClientAsync(await AddBobAsync());

        using var refused = await FailAsync(client, await StartAsync(client), "invalid_request");
        var second = refused.Headers.Location!;
        Assert.StartsWith(FakeIdp.Issuer, second.AbsoluteUri, StringComparison.Ordinal);
        Assert.DoesNotContain("prompt=", second.Query, StringComparison.Ordinal);

        using var again = await FailAsync(client, second, "invalid_request");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task A_link_that_fails_at_the_provider_leads_back_to_the_account_page()
    {
        await _test.ConfigureAsync();
        using var client = await _test.SignedInClientAsync(await AddBobAsync());

        using var cancelled = await FailAsync(client, await StartAsync(client), "access_denied");

        Assert.Contains("href=\"/account/security#sign-ins\"", await cancelled.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_identity_of_another_account_isnt_offered()
    {
        await _test.ConfigureAsync();
        await LinkInDatabaseAsync(await _test.AddUserAsync("alice", GroupLevels.User), "keycloak", "sub-alice");
        using var client = await _test.SignedInClientAsync(await AddBobAsync());

        using var refused = await AnswerAsync(client);

        Assert.Contains("already linked to another HomePort account", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Single(await LinksAsync());
    }

    [Fact]
    public async Task A_link_made_by_itself_on_a_first_sign_in_is_announced_too()
    {
        await using var smtp = new FakeSmtpServer();
        await SendMailToAsync(smtp);
        await _test.ConfigureAsync();
        await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        using var client = _test.Client();

        using var signedIn = await _test.SignInAsync(client);
        using var again = await _test.SignInAsync(client);

        Assert.Equal("Linked keycloak automatically", await DetailAsync(OidcAccounts.LinkAction));
        await smtp.WaitForAsync(m => m.To.Contains("alice@example.test", StringComparison.Ordinal) && m.Subject == "A sign-in was linked to your HomePort account");
    }

    [Fact]
    public async Task After_a_password_change_the_page_lists_what_still_signs_in()
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);
        Assert.DoesNotContain("password-linked", await PageAsync(client, Page + "?password=changed&ended=0"), StringComparison.Ordinal);

        await LinkInDatabaseAsync(user, "keycloak", "sub-bob");
        var page = await PageAsync(client, Page + "?password=changed&ended=0");

        Assert.Contains("Keycloak can still sign in to your account.", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/account/security?signin=unlink&provider=keycloak#sign-ins\">Unlink Keycloak</a>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_local_account_gets_no_link()
    {
        await _test.ConfigureAsync();
        var user = await AddBobAsync();
        using var client = await _test.SignedInClientAsync(user);
        using var found = await AnswerAsync(client);
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsLocalAccount, true), Ct));

        Assert.DoesNotContain("id=\"sign-ins\"", await PageAsync(client), StringComparison.Ordinal);
        using var saved = await SaveAsync(client, found.Headers.Location!);
        Assert.Contains(LocalAccount.NoOtherSignIn, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        using var refused = await AnswerAsync(client);
        Assert.Contains(LocalAccount.NoOtherSignIn, WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Empty(await LinksAsync());
    }

    [Fact]
    public async Task The_section_is_hidden_with_nothing_to_link()
    {
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);

        Assert.DoesNotContain("Linked sign-ins", await PageAsync(client), StringComparison.Ordinal);
    }

    /// <summary>"Link this account" on the page the provider's answer led to.</summary>
    internal static async Task<HttpResponseMessage> SaveAsync(HttpClient client, Uri review)
    {
        var ticket = QueryHelpers.ParseQuery(new Uri(new Uri("https://homeport.test"), review).Query)["ticket"].ToString();
        Assert.NotEmpty(ticket);
        return await client.PostAsync(new Uri(AccountLinkEndpoints.SavePath, UriKind.Relative),
            new FormUrlEncodedContent([new("__RequestVerificationToken", await TokenAsync(client)), new("ticket", ticket)]), Ct);
    }

    private Task<User> AddBobAsync() =>
        _test.AddUserAsync("bob", GroupLevels.User, "bob@example.test", u => u.PasswordHash = UserRules.HashPassword(u, Password));

    // Linked the day before, so it counts as linked before the sessions the test starts.
    private Task<int> LinkInDatabaseAsync(User user, string provider, string subject) => _test.WithDbAsync(db =>
    {
        db.ExternalLogins.Add(new ExternalLogin { Provider = provider, Issuer = FakeIdp.Issuer, Subject = subject, UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-1) });
        return db.SaveChangesAsync(Ct);
    });

    private async Task SendMailToAsync(FakeSmtpServer smtp)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(MailSettings.Section, new MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        }, Ct);
    }

    // "Confirm with ..." on the section, as the person with this subject at the provider.
    private async Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string provider, string subject, string ask = AccountLinkEndpoints.AskLink, string[]? amr = null, string? rd = null, bool signIns = true)
    {
        var back = Uri.EscapeDataString(rd ?? $"{Page}?signin={ask}&provider=keycloak#sign-ins");
        using var start = await client.GetAsync(new Uri($"/oidc/{provider}/confirm?rd={back}{(signIns ? "&signins=1" : null)}", UriKind.Relative), Ct);
        var authorize = start.Headers.Location!;
        Assert.StartsWith(FakeIdp.Issuer, authorize.OriginalString, StringComparison.Ordinal);
        var before = _test.Idp.Claims;
        _test.Idp.Claims = FakeIdp.Person(subject, "someone", null);
        if (amr is not null)
        {
            _test.Idp.Claims["amr"] = amr;
        }

        var response = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}", provider);
        _test.Idp.Claims = before;
        return response;
    }

    // The button, the provider, and back to HomePort.
    private async Task<HttpResponseMessage> AnswerAsync(HttpClient client, Uri? authorize = null)
    {
        authorize ??= await StartAsync(client);
        return await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");
    }

    private static Task<HttpResponseMessage> FailAsync(HttpClient client, Uri authorize, string error) => CallbackAsync(client, authorize, $"error={error}");

    private static Task<HttpResponseMessage> CallbackAsync(HttpClient client, Uri authorize, string answer, string provider = "keycloak") =>
        client.GetAsync(new Uri($"/api/v2/oidc/{provider}/callback?{answer}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);

    // The form, then the page that goes on by itself, up to the provider's address.
    internal static async Task<Uri> StartAsync(HttpClient client, string? password = Password, string? code = null)
    {
        using var posted = await PostAsync(client, AccountLinkEndpoints.LinkPath, password: password, code: code);
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        var next = WebUtility.HtmlDecode(Refresh().Match(await posted.Content.ReadAsStringAsync(Ct)).Groups[1].Value);
        Assert.StartsWith("/oidc/keycloak/link?", next, StringComparison.Ordinal);
        using var link = await client.GetAsync(new Uri(next, UriKind.Relative), Ct);
        Assert.StartsWith(FakeIdp.Issuer, link.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
        return link.Headers.Location;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string provider = "keycloak", string? password = null, string? code = null) =>
        await client.PostAsync(new Uri(path, UriKind.Relative), new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", await TokenAsync(client)), new("provider", provider),
            new("password", password ?? string.Empty), new("code", code ?? string.Empty),
        ]), Ct);

    private static async Task<string> TokenAsync(HttpClient client) =>
        WebUtility.HtmlDecode(AntiforgeryToken().Match(await client.GetStringAsync(new Uri(Page, UriKind.Relative), Ct)).Groups[1].Value);

    private static async Task<string> PageAsync(HttpClient client, string path = Page) =>
        WebUtility.HtmlDecode(await client.GetStringAsync(new Uri(path, UriKind.Relative), Ct));

    private Task<List<(int, string)>> LinksAsync() =>
        _test.WithDbAsync(async db => (await db.ExternalLogins.Select(l => new { l.UserId, l.Provider }).ToListAsync(Ct)).ConvertAll(l => (l.UserId, l.Provider)));

    private Task<string?> DetailAsync(string action) => _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == action).Select(a => a.Detail).SingleAsync(Ct));

    [GeneratedRegex("http-equiv=\"refresh\" content=\"0;url=([^\"]+)\"")]
    private static partial Regex Refresh();

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
