using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

public sealed partial class SigninTests : IClassFixture<SigninFixture>
{
    private readonly SigninFixture _fixture;

    public SigninTests(SigninFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_page_signs_a_local_user_in_and_returns_to_rd()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("page-alice", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "?rd=%2Fadmin%3Fx%3D1", "signin", ("Username", "Page-Alice"), ("Password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin?x=1", Target(response));
        Assert.NotNull(SigninFixture.FindCookie(response, AuthSetup.CookieName));
        Assert.NotNull(SigninFixture.FindCookie(response, CompatKeys.CookiePrefix));
        var session = await SessionOfAsync(user.Id);
        Assert.InRange(session.Expires - session.Created, TimeSpan.FromHours(23), TimeSpan.FromHours(25));
    }

    [Fact]
    public async Task Remember_me_uses_the_configured_days()
    {
        await UseSettingsAsync(s => s.RememberMeDays = 30);
        var user = await _fixture.AddUserAsync("remembered", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", "remembered"), ("Password", "Correct-horse-1"), ("Remember", "true"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var session = await SessionOfAsync(user.Id);
        Assert.InRange(session.Expires - session.Created, TimeSpan.FromDays(29.9), TimeSpan.FromDays(30.1));
    }

    [Fact]
    public async Task A_wrong_password_gets_one_generic_message_and_no_session()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("page-bob", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();

        using var wrongPassword = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", "page-bob"), ("Password", "Wrong-guess-77"));
        using var unknownUser = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", "nobody-here"), ("Password", "Wrong-guess-77"));

        foreach (var response in new[] { wrongPassword, unknownUser })
        {
            var html = await response.Content.ReadAsStringAsync(Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("That user name and password didn&#x27;t work.", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Wrong-guess-77", html, StringComparison.Ordinal);
            Assert.Null(SigninFixture.FindCookie(response, AuthSetup.CookieName));
        }
    }

    [Theory]
    [InlineData("https://evil.example/steal", "/")]
    [InlineData("//evil.example/steal", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("javascript:alert(1)", "/")]
    [InlineData("/tabs/1?view=full", "/tabs/1?view=full")]
    [InlineData("https://sonarr.example.com/calendar?week=2", "/signin/continue?rd=https%3A%2F%2Fsonarr.example.com%2Fcalendar%3Fweek%3D2")]
    [InlineData("https://example.com.evil.example/", "/")]
    // HomePort's own addresses that can redirect to another host: the browser would block that redirect of the form post.
    [InlineData("/gate/handshake?app=1&state=x", "/signin/continue?rd=%2Fgate%2Fhandshake%3Fapp%3D1%26state%3Dx")]
    [InlineData("/tab/Notes?at=%2Fx", "/signin/continue?rd=%2Ftab%2FNotes%3Fat%3D%252Fx")]
    [InlineData("/tabs", "/tabs")]
    [InlineData("https://localhost/tabs/1?view=full", "/tabs/1?view=full")]
    [InlineData("https://localhost/tab/Notes", "/signin/continue?rd=%2Ftab%2FNotes")]
    [InlineData("/api/v2/status", "/")]
    [InlineData("https://localhost/api/v2/status", "/")]
    public async Task Return_urls_only_go_to_homeport_or_configured_hosts(string rd, string expected)
    {
        await UseSettingsAsync(s => s.ReturnHosts = ["*.example.com"]);
        var name = "rd-" + Guid.NewGuid().ToString("N")[..8];
        await _fixture.AddUserAsync(name, "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "?rd=" + Uri.EscapeDataString(rd), "signin", ("Username", name), ("Password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, Target(response));
    }

    [Fact]
    public async Task Signed_in_the_page_sends_a_cross_site_visit_through_the_landing_page()
    {
        await UseSettingsAsync(s => s.ReturnHosts = ["*.example.com"]);
        var name = "again-" + Guid.NewGuid().ToString("N")[..8];
        await _fixture.AddUserAsync(name, "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();
        using var signIn = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", name), ("Password", "Correct-horse-1"));
        var rd = "/signin?rd=" + Uri.EscapeDataString("https://sonarr.example.com/calendar");

        using var crossSite = new HttpRequestMessage(HttpMethod.Get, new Uri(rd, UriKind.Relative));
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var fromLink = await client.SendAsync(crossSite, Cancel);
        using var sameSite = new HttpRequestMessage(HttpMethod.Get, new Uri(rd, UriKind.Relative));
        sameSite.Headers.Add("Sec-Fetch-Site", "same-site");
        using var fromHomePort = await client.SendAsync(sameSite, Cancel);

        // A redirect straight back would still be cross-site, and the gate would send it here again.
        Assert.Equal(HttpStatusCode.Redirect, fromLink.StatusCode);
        Assert.Equal("/signin/continue?rd=https%3A%2F%2Fsonarr.example.com%2Fcalendar", Target(fromLink));
        // Otherwise a plain redirect, so a browser still stops any other loop.
        Assert.Equal(HttpStatusCode.Redirect, fromHomePort.StatusCode);
        Assert.Equal("https://sonarr.example.com/calendar", Target(fromHomePort));
    }

    [Fact]
    public async Task Another_host_is_reached_through_a_same_origin_landing_page()
    {
        await UseSettingsAsync(s => s.ReturnHosts = ["*.example.com"]);
        using var client = _fixture.Factory.AnonymousClient();

        using var allowed = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString("https://sonarr.example.com/calendar?week=2&x=\"1\""), UriKind.Relative), Cancel);
        var html = await allowed.Content.ReadAsStringAsync(Cancel);
        using var refused = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString("https://evil.example/"), UriKind.Relative), Cancel);
        using var local = await client.GetAsync(new Uri("/signin/continue?rd=%2Ftabs%2F2", UriKind.Relative), Cancel);

        // A fresh navigation (not a redirect of the form post), so form-action 'self' doesn't apply.
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("<meta http-equiv=\"refresh\" content=\"0;url=https://sonarr.example.com/calendar?week=2&amp;x=%221%22\"", html, StringComparison.Ordinal);
        Assert.Contains("form-action 'self'", allowed.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal("/", Target(refused));
        Assert.Equal(HttpStatusCode.Redirect, local.StatusCode);
        Assert.Equal("/tabs/2", Target(local));
    }

    [Fact]
    public async Task A_two_factor_code_goes_on_to_a_gated_app_through_the_landing_page()
    {
        await UseSettingsAsync();
        await AddTwoFactorUserAsync("totp-gated", Totp.NewSecret(), ["abcde-fghjk"]);
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        var rd = "?rd=" + Uri.EscapeDataString("/gate/handshake?app=1&state=x");

        using var password = await SigninFixture.PostSignInPageAsync(client, ip, rd, "signin", ("Username", "totp-gated"), ("Password", "Correct-horse-1"));
        var html = await password.Content.ReadAsStringAsync(Cancel);
        using var code = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin" + rd, UriKind.Relative), html, "signin-2fa",
            ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", "abcde-fghjk"));

        Assert.Equal(HttpStatusCode.Redirect, code.StatusCode);
        Assert.Equal("/signin/continue?rd=%2Fgate%2Fhandshake%3Fapp%3D1%26state%3Dx", Target(code));
    }

    [Fact]
    public async Task A_homeport_address_that_may_leave_gets_the_landing_page_too()
    {
        await UseSettingsAsync();
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString("/gate/handshake?app=1&state=x"), UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("content=\"0;url=/gate/handshake?app=1&amp;state=x\"", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/gate/handshake?app=1&state=x")]
    [InlineData("/GATE/Handshake?app=1&state=x")]
    [InlineData("/gate/jellyfin?app=1&state=x")]
    [InlineData("/tab/Notes?at=%2Fx")]
    [InlineData("/tab/100%25%20fun")]
    [InlineData("/tab/AC%2FDC%20Live")]
    [InlineData("/oidc/entra/confirm")]
    [InlineData("/api/v2/oidc/entra/authorize?rd=%2F")]
    [InlineData("/api/v2/oauth/trakt")]
    [InlineData("https://localhost/tab/Notes")]
    [InlineData("https://LOCALHOST/gate/handshake?app=1")]
    [InlineData("https://sonarr.example.com/api/v2/status")]
    public Task Landing_page_for_addresses_that_leave_homeport(string rd) => CheckLandingPageAsync(rd, null);

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/tabs/2?x=1", "/tabs/2?x=1")]
    [InlineData("/admin/users", "/admin/users")]
    [InlineData("/gate", "/gate")]
    [InlineData("/gate/other", "/gate/other")]
    [InlineData("/gate/handshake/more", "/gate/handshake/more")]
    [InlineData("/gate/handshake/", "/gate/handshake/")]
    [InlineData("/gate%2Fhandshake", "/gate%2Fhandshake")]
    [InlineData("/oidc/entra/link?rd=%2Faccount", "/oidc/entra/link?rd=%2Faccount")]
    [InlineData("/tab/a%2F%2E%2E%2F..%2Fapi%2Fv2%2Fstatus", "/")]
    [InlineData("/tab/a%2F%252E%252E%2F..%2Fapi%2Fv2%2Fstatus", "/")]
    [InlineData("/gate\\handshake", null)]
    [InlineData("/x/../gate/handshake", null)]
    [InlineData("/oidc/entra/other", "/oidc/entra/other")]
    [InlineData("https://localhost/tabs/2", "/tabs/2")]
    [InlineData("http://localhost/tabs/2", "/tabs/2")]
    [InlineData("/api", "/")]
    [InlineData("/api?v1/status", "/")]
    [InlineData("/api/v2/status", "/")]
    [InlineData("/API/V2/status", "/")]
    [InlineData("/%61pi/v2/status", "/")]
    [InlineData("/%2561pi/v2/status", "/")]
    [InlineData("/gate/../api/v2/status", "/")]
    [InlineData("/gate/%2e%2e/api/v2/status", "/")]
    [InlineData("/gate/handshake/../../api/v2/status", "/")]
    [InlineData("/gate/..%2Fapi%2Fv2%2Fstatus", "/")]
    [InlineData("/gate/..%5Capi/v2/status", "/")]
    [InlineData("/gate\\..\\api\\v2\\status", "/")]
    [InlineData("/tab/../api/v2/status", "/")]
    [InlineData("/tab/%2e%2e/api/v2/status", "/")]
    [InlineData("/tab/..%2F..%2Fapi/v2/status", "/")]
    [InlineData("/x//..//../api/v2/status", "/")]
    [InlineData("/x%2Fy/../api/v2/status", "/")]
    [InlineData("/api/v2/status/..%2F..%2F..%2Ftabs", "/")]
    [InlineData("/api/v2/oidc/entra/authorize/../../../status", "/")]
    [InlineData("/api/v2/oidc/entra/callback", "/")]
    [InlineData("/admin/audit/export", "/")]
    [InlineData("https://localhost/api/v2/status", "/")]
    [InlineData("http://localhost/api/v2/status", "/")]
    [InlineData("https://LOCALHOST:443/x/../api/v2/status", "/")]
    [InlineData("https://localhost:8443/api/v2/status", "/")]
    public Task No_landing_page_for_addresses_that_stay_on_homeport(string rd, string? expected) => CheckLandingPageAsync(rd, expected ?? rd);

    [Theory]
    [InlineData("/admin/plans/1", "/admin/plans/1?confirm=unavailable")]
    [InlineData("/api/v2/status", "/?confirm=unavailable")]
    public async Task A_confirmation_returns_to_a_page(string rd, string expected)
    {
        await UseSettingsAsync();
        var name = "confirm-" + Guid.NewGuid().ToString("N")[..8];
        await _fixture.AddUserAsync(name, "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();
        using var signIn = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", name), ("Password", "Correct-horse-1"));

        using var response = await client.GetAsync(new Uri("/oidc/entra/confirm?rd=" + Uri.EscapeDataString(rd), UriKind.Relative), Cancel);

        Assert.Equal(expected, Target(response));
    }

    private async Task CheckLandingPageAsync(string rd, string? redirect)
    {
        await UseSettingsAsync(s => s.ReturnHosts = ["*.example.com"]);
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString(rd), UriKind.Relative), Cancel);

        if (redirect is null)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("http-equiv=\"refresh\"", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // As the browser would resolve it, dot segments and backslashes included.
        Assert.Equal(new Uri(new Uri("https://localhost"), redirect).PathAndQuery, new Uri(new Uri("https://localhost"), response.Headers.Location!).PathAndQuery);
    }

    [Fact]
    public async Task An_unticked_remember_me_stays_unticked_after_a_failed_post()
    {
        await UseSettingsAsync(s => s.RememberMeDefault = true);
        using var client = _fixture.Factory.AnonymousClient();

        var fresh = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel);
        using var failed = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", "nobody-remembered"), ("Password", "wrong"));
        var afterPost = await failed.Content.ReadAsStringAsync(Cancel);

        Assert.Matches(RememberBox(true), fresh);
        Assert.Matches(RememberBox(false), afterPost);
    }

    [Fact]
    public async Task Oversized_names_and_passwords_are_refused_and_share_one_lockout()
    {
        await UseSettingsAsync(s => s.MaxLoginAttempts = 2);
        await _fixture.AddUserAsync("bounded", "Correct-horse-1");
        var ip = SigninFixture.NewIp();

        using var longName = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", new string('a', PasswordSignIn.MaxNameLength + 1)), ("password", "x"));
        using var longPassword = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "bounded"), ("password", new string('p', PasswordSignIn.MaxPasswordLength + 1)));
        using var thirdOversized = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", new string('b', 5000)), ("password", "x"));
        using var realAccount = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "bounded"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, longName.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, longPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, thirdOversized.StatusCode);
        // The real account was never charged for any of it.
        Assert.Equal(HttpStatusCode.OK, realAccount.StatusCode);
    }

    [Fact]
    public async Task Only_ascii_letters_are_case_insensitive_in_user_names()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("ÄDoe", "Upper-pass-1");
        await _fixture.AddUserAsync("äDoe", "Lower-pass-1");

        using var upper = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "ÄDOE"), ("password", "Upper-pass-1"));
        using var lower = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "äDoe"), ("password", "Lower-pass-1"));
        using var crossed = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "äDoe"), ("password", "Upper-pass-1"));

        Assert.Equal(HttpStatusCode.OK, upper.StatusCode);
        Assert.Equal(HttpStatusCode.OK, lower.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, crossed.StatusCode);
        Assert.Equal("Ädoe", PasswordSignIn.NormalizeUsername(" ÄDOE "));
    }

    [Fact]
    public async Task Simultaneous_first_directory_sign_ins_end_up_in_one_account()
    {
        await UseLdapAsync(LdapSettings.Both);
        _fixture.Ldap.Accounts["newcomer@corp.test"] = "Dir-pass-1";
        Task<HttpResponseMessage> SignInAsync() =>
            SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "newcomer"), ("password", "Dir-pass-1"));

        // The first sign-in looks the name up (no account yet), and while its directory bind is in flight three more race
        // each other to create the account and its link; only then does the first one carry on. That's the interleaving
        // that used to refuse the first one, so it happens every run rather than now and then.
        HttpResponseMessage[] racers = [];
        var first = 0;
        _fixture.Ldap.DuringBind = async () =>
        {
            if (Interlocked.Exchange(ref first, 1) == 0)
            {
                racers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SignInAsync()));
            }
        };

        var firstResponse = await SignInAsync();
        HttpResponseMessage[] responses = [firstResponse, .. racers];

        Assert.Equal(4, responses.Length);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var users = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Username == "newcomer").Select(u => u.Id).ToListAsync(Cancel));
        var userId = Assert.Single(users);
        Assert.Equal(1, await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().ExternalLogins.CountAsync(l => l.Subject == "newcomer" && l.UserId == userId, Cancel)));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task An_imported_bcrypt_hash_signs_in_and_is_replaced()
    {
        await UseSettingsAsync();
        var bcrypt = "$2y$" + BCrypt.Net.BCrypt.HashPassword("Imported-pass-9", 4)[4..];
        var user = await _fixture.AddUserAsync("imported", null, change: u => u.PasswordHash = bcrypt);
        using var client = _fixture.Factory.AnonymousClient();

        using var first = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "imported"), ("password", "Imported-pass-9"));
        var rehashed = (await _fixture.ReloadAsync(user.Id)).PasswordHash!;
        using var second = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "imported"), ("password", "Imported-pass-9"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.DoesNotContain("$2", rehashed, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    [Fact]
    public async Task Repeated_failures_lock_the_account_out_on_the_server()
    {
        await UseSettingsAsync(s => s.MaxLoginAttempts = 3);
        var target = await _fixture.AddUserAsync("target", "Correct-horse-1");
        await _fixture.AddUserAsync("bystander", "Correct-horse-1");
        var ip = SigninFixture.NewIp();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var attempt = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", "target"), ("password", "guess-" + i));
            statuses.Add(attempt.StatusCode);
        }

        // A fresh client (no lockout cookie) with the right password, even from elsewhere: still locked.
        using var correct = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "target"), ("password", "Correct-horse-1"));
        using var other = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", "bystander"), ("password", "Correct-horse-1"));

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden], statuses);
        Assert.Equal(HttpStatusCode.Forbidden, correct.StatusCode);
        Assert.Contains("User is locked out", await correct.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        // The lockout itself is in the audit log once, for the security alerts.
        var lockouts = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog
            .Where(a => a.Action == HomePort.Web.SecurityAlerts.AuditAlerts.LockoutAction && a.UserId == target.Id).CountAsync(Cancel));
        Assert.Equal(1, lockouts);
    }

    [Fact]
    public async Task An_address_locked_out_is_audited_without_the_last_account_tried()
    {
        // Three failures lock an account, nine an address: two each for four accounts and one more for a fifth.
        await UseSettingsAsync(s => s.MaxLoginAttempts = 3);
        var names = Enumerable.Range(0, 5).Select(i => $"spray-target-{i}").ToList();
        foreach (var name in names)
        {
            await _fixture.AddUserAsync(name, "Correct-horse-1");
        }

        var ip = SigninFixture.NewIp();
        foreach (var name in names.SelectMany(name => new[] { name, name }).Take(9))
        {
            using var attempt = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", name), ("password", "wrong-guess"));
        }

        var lockout = Assert.Single(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog
            .Where(a => a.Action == HomePort.Web.SecurityAlerts.AuditAlerts.LockoutAction && a.Detail!.StartsWith($"ip={ip} ")).ToListAsync(Cancel)));
        Assert.Null(lockout.UserId);
        Assert.Null(lockout.Username);
        Assert.Equal($"ip={ip} {HomePort.Web.SecurityAlerts.AuditAlerts.LockedAddress}", lockout.Detail);
    }

    [Fact]
    public async Task A_sign_in_entry_names_the_session_it_started()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("session-named", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "session-named"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.SingleAsync(a => a.Action == "signin.ok" && a.UserId == user.Id, Cancel));
        Assert.Equal((await SessionOfAsync(user.Id)).Id, entry.SessionId);
    }

    [Fact]
    public async Task The_client_counter_and_lockout_cookie_are_honoured()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("counted", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();

        using var overLimit = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "counted"), ("password", "Correct-horse-1"), ("loginAttempts", "6"));
        using var failed = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "counted"), ("password", "nope"));

        Assert.Equal(HttpStatusCode.Forbidden, overLimit.StatusCode);
        Assert.Contains(SigninFixture.SetCookies(overLimit), c => c.StartsWith("lockout=60000;", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        Assert.Contains("User credentials incorrect", await failed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_directory_sign_in_creates_the_user_with_the_directory_email()
    {
        await UseLdapAsync(LdapSettings.Both);
        _fixture.Ldap.Accounts["newperson@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.People["newperson"] = new LdapPerson("new.person@corp.test", "New Person", null);

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "NewPerson"), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.SingleAsync(u => u.Username == "newperson", Cancel));
        Assert.Equal("new.person@corp.test", user.Email);
        Assert.Equal(GroupLevels.User, user.GroupId);
        Assert.Equal("ldap", user.AuthSource);
        Assert.True(user.IdentifiersTrusted);
        Assert.True(LocalPasswords.Verify(user, "Dir-pass-1", out _));
        Assert.True(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == "ldap" && l.Subject == "newperson", Cancel)));
        // New directory accounts get the remembered lifetime even without "remember".
        var session = await SessionOfAsync(user.Id);
        Assert.InRange(session.Expires - session.Created, TimeSpan.FromDays(6.9), TimeSpan.FromDays(7.1));
        Assert.Contains(_fixture.Ldap.Binds, b => b.Name == "newperson@corp.test" && b.Lookup?.LoginName == "newperson");
    }

    [Fact]
    public async Task A_directory_sign_in_keeps_the_entrys_object_id_unless_another_account_has_it()
    {
        await UseLdapAsync(LdapSettings.Both);
        var objectId = Guid.NewGuid();
        _fixture.Ldap.Accounts["guid.person@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.People["guid.person"] = new LdapPerson("guid.person@corp.test", "Guid Person", null, DirectoryObjectId: objectId);
        _fixture.Ldap.Accounts["guid.copycat@corp.test"] = "Dir-pass-2";
        _fixture.Ldap.People["guid.copycat"] = new LdapPerson("guid.copycat@corp.test", "Copycat", null, DirectoryObjectId: Guid.NewGuid());
        using var own = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "guid.copycat"), ("password", "Dir-pass-2"));
        // Now signing in as an entry whose id another account already has: the copycat keeps neither.
        _fixture.Ldap.People["guid.copycat"] = new LdapPerson("guid.copycat@corp.test", "Copycat", null, DirectoryObjectId: objectId);

        using var first = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "guid.person"), ("password", "Dir-pass-1"));
        using var second = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "guid.copycat"), ("password", "Dir-pass-2"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var ids = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AsNoTracking()
            .Where(u => u.Username == "guid.person" || u.Username == "guid.copycat").ToDictionaryAsync(u => u.Username, u => u.DirectoryObjectId, Cancel));
        Assert.Equal(objectId, ids["guid.person"]);
        Assert.Null(ids["guid.copycat"]);
    }

    [Fact]
    public async Task The_entrys_object_id_isnt_stored_once_the_account_changed_during_the_sign_in()
    {
        var user = await _fixture.AddUserAsync("guid.stale", "Old-pass-1");
        var scopes = _fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>();
        var stamp = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Id == user.Id).Select(u => u.SecurityStamp).SingleAsync(Cancel));
        Task<Guid?> StoredAsync() => _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Id == user.Id).Select(u => u.DirectoryObjectId).SingleAsync(Cancel));

        // A password reset (a new stamp) committed while the sign-in ran: it wins, and nothing is stored.
        await DirectoryObjectIds.RecordAsync(scopes, user.Id, "an-older-stamp", Guid.NewGuid(), NullLogger.Instance, Cancel);
        Assert.Null(await StoredAsync());

        var objectId = Guid.NewGuid();
        await DirectoryObjectIds.RecordAsync(scopes, user.Id, stamp, objectId, NullLogger.Instance, Cancel);
        Assert.Equal(objectId, await StoredAsync());
    }

    [Fact]
    public async Task Directory_sign_ins_refresh_an_ordinary_users_local_password_so_both_survives_an_outage()
    {
        await UseLdapAsync(LdapSettings.Both);
        var user = await _fixture.AddUserAsync("dirsync", "Old-pass-1", change: u => u.AuthSource = "import");
        _fixture.Ldap.Accounts["dirsync@corp.test"] = "New-pass-2";

        using var viaDirectory = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "dirsync"), ("password", "New-pass-2"));
        _fixture.Ldap.Outage = LdapBindStatus.Unreachable;
        using var whileDown = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "dirsync"), ("password", "New-pass-2"));
        using var oldPassword = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "dirsync"), ("password", "Old-pass-1"));

        Assert.Equal(HttpStatusCode.OK, viaDirectory.StatusCode);
        Assert.Equal(HttpStatusCode.OK, whileDown.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, oldPassword.StatusCode);
        var saved = await _fixture.ReloadAsync(user.Id);
        Assert.True(LocalPasswords.Verify(saved, "New-pass-2", out _));
        Assert.True(saved.PasswordFromDirectory);
    }

    [Fact]
    public async Task Confirming_with_the_directorys_password_says_when_the_directory_does_not_answer()
    {
        await UseLdapAsync(LdapSettings.External);
        var user = await _fixture.AddUserAsync("dirdown", "Old-pass-1", GroupLevels.Admin, change: u => u.AuthSource = "ldap");
        _fixture.Ldap.Accounts["dirdown@corp.test"] = "New-pass-2";
        var directory = new LdapSettings { Enabled = true, Mode = LdapSettings.External, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" };
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "ldap", Issuer = PasswordSignIn.DirectoryIssuer(directory), Subject = "dirdown", UserId = user.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        async Task<(HttpStatusCode Status, string Body)> TryAsync(string password)
        {
            using var response = await client.PutAsJsonAsync(new Uri("/api/v2/config", UriKind.Relative), new Dictionary<string, string> { ["loginAttempts"] = "7", ["current_password"] = password }, Cancel);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
        }

        _fixture.Ldap.Outage = LdapBindStatus.Unreachable;
        var down = await TryAsync("New-pass-2");
        _fixture.Ldap.Outage = null;
        var wrong = await TryAsync("Old-pass-1");
        var right = await TryAsync("New-pass-2");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.Status);
        Assert.Contains("directory doesn", down.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, wrong.Status);
        Assert.Contains("current_password isn", wrong.Body, StringComparison.Ordinal);
        Assert.True(right.Status == HttpStatusCode.OK, right.Body);
    }

    [Fact]
    public async Task An_old_directory_password_the_directory_refuses_signs_nobody_in_but_still_works_offline()
    {
        await UseLdapAsync(LdapSettings.Both);
        var user = await _fixture.AddUserAsync("dircopy", "Old-pass-1", change: u => u.AuthSource = "import");
        _fixture.Ldap.Accounts["dircopy@corp.test"] = "Old-pass-1";
        using var first = await LoginAsync("dircopy", "Old-pass-1");
        _fixture.Ldap.Accounts["dircopy@corp.test"] = "New-pass-2";

        using var stale = await LoginAsync("dircopy", "Old-pass-1");
        _fixture.Ldap.Outage = LdapBindStatus.Unreachable;
        using var offline = await LoginAsync("dircopy", "Old-pass-1");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, offline.StatusCode);
        Assert.True(await _fixture.Factory.QueryAsync(db => db.AuditLog.AnyAsync(e => e.UserId == user.Id && e.Action == "signin.stale-password-refused", Cancel)));
    }

    [Fact]
    public async Task A_password_set_on_purpose_outlasts_directory_sign_ins_and_refusals()
    {
        await UseLdapAsync(LdapSettings.Both);
        var user = await _fixture.AddUserAsync("onpurpose", "Home-pass-1", change: u => (u.AuthSource, u.PasswordFromDirectory) = (DirectoryIdentity.Provider, false));
        _fixture.Ldap.Accounts["onpurpose@corp.test"] = "Directory-pass-2";

        using var viaDirectory = await LoginAsync("onpurpose", "Directory-pass-2");
        using var viaHomePort = await LoginAsync("onpurpose", "Home-pass-1");

        Assert.Equal(HttpStatusCode.OK, viaDirectory.StatusCode);
        Assert.Equal(HttpStatusCode.OK, viaHomePort.StatusCode);
        Assert.False((await _fixture.ReloadAsync(user.Id)).PasswordFromDirectory);
    }

    [Theory]
    [InlineData(GroupLevels.User, false, null, HttpStatusCode.Unauthorized)]
    [InlineData(GroupLevels.User, true, null, HttpStatusCode.OK)]
    // A directory sign-in abandoned at the two-factor step could have overwritten it without a trace.
    [InlineData(GroupLevels.User, true, "secret", HttpStatusCode.Unauthorized)]
    [InlineData(GroupLevels.User, true, "reset", HttpStatusCode.Unauthorized)]
    [InlineData(GroupLevels.CoAdmin, false, null, HttpStatusCode.OK)]
    public async Task A_password_from_before_provenance_is_a_directory_copy_unless_something_shows_it_was_set(
        int group, bool reset, string? twoFactor, HttpStatusCode expected)
    {
        await UseLdapAsync(LdapSettings.Both);
        var name = $"legacy{group}{reset}{twoFactor}".ToLowerInvariant();
        var user = await _fixture.AddUserAsync(name, "Stored-pass-1", group, change: u => u.AuthSource = DirectoryIdentity.Provider);
        if (twoFactor == "secret")
        {
            await _fixture.WithScopeAsync(async s =>
            {
                await s.GetRequiredService<SecretStore>().ApplyAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXP");
                return true;
            });
        }

        if (reset)
        {
            await _fixture.Factory.UpdateAsync(async db =>
            {
                db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow, Action = "user.password-reset", Detail = AdminAudit.Describe("User", user.Id, user.Username) });
                await db.SaveChangesAsync(Cancel);
            });
        }

        if (twoFactor == "reset")
        {
            var admin = await _fixture.AddUserAsync(name + "-admin", "Admin-pass-1", GroupLevels.Admin);
            await _fixture.WithScopeAsync(s => TwoFactorReset.ResetAsync(s.GetRequiredService<HomePortDb>(), s.GetRequiredService<SecretStore>(),
                TimeProvider.System, user.Id, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null), Cancel));
        }

        _fixture.Ldap.Accounts[name + "@corp.test"] = "Directory-pass-2";
        using var response = await LoginAsync(name, "Stored-pass-1");

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(false, true, "DC=corp,DC=test", HttpStatusCode.Unauthorized)]
    [InlineData(true, false, "DC=corp,DC=test", HttpStatusCode.OK)]
    [InlineData(true, true, "DC=corp,DC=test", HttpStatusCode.Unauthorized)]
    // People outside the base DN can still bind, so not finding them there says nothing.
    [InlineData(true, false, "OU=People,DC=corp,DC=test", HttpStatusCode.Unauthorized)]
    public async Task An_imported_password_of_a_name_the_directory_knows_is_a_directory_copy(bool lookupAccount, bool inDirectory, string baseDn, HttpStatusCode expected)
    {
        await UseLdapAsync(LdapSettings.Both, ldap => (ldap.BindUsername, ldap.BaseDn) = (lookupAccount ? "lookup@corp.test" : string.Empty, baseDn));
        _fixture.Ldap.Accounts["lookup@corp.test"] = "Lookup-pass-1";
        await _fixture.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().ApplyAsync(LdapSettings.BindPasswordSecret, "Lookup-pass-1");
            return true;
        });
        var name = $"unlinked{lookupAccount}{inDirectory}{baseDn[0]}".ToLowerInvariant();
        await _fixture.AddUserAsync(name, "Organizr-pass-1", change: u => u.AuthSource = "import");
        if (inDirectory)
        {
            _fixture.Ldap.Accounts[name + "@corp.test"] = "Directory-pass-2";
            _fixture.Ldap.People[name] = new LdapPerson(null, null, null);
        }

        using var response = await LoginAsync(name, "Organizr-pass-1");

        Assert.Equal(expected, response.StatusCode);
        if (lookupAccount && inDirectory)
        {
            // Found once, so it stays a copy after the directory account is gone.
            _fixture.Ldap.Accounts.Remove(name + "@corp.test");
            _fixture.Ldap.People.Remove(name);
            using var again = await LoginAsync(name, "Organizr-pass-1");
            Assert.Equal(expected, again.StatusCode);
        }
    }

    [Fact]
    public async Task Legacy_privileged_and_once_linked_passwords_of_unknown_origin_count_as_copies()
    {
        var coAdmin = await _fixture.AddUserAsync("legacy-coadmin", "Stored-pass-1", GroupLevels.CoAdmin, change: u => u.AuthSource = DirectoryIdentity.Provider);
        // Imported, set since, and with two-factor sign-in: it may have been linked and overwritten in between.
        var unlinked = await _fixture.AddUserAsync("legacy-unlinked", "Stored-pass-1", change: u => u.AuthSource = "import");
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow, Action = "user.password-reset", Detail = AdminAudit.Describe("User", unlinked.Id, unlinked.Username) });
            await db.SaveChangesAsync(Cancel);
        });

        await _fixture.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().ApplyAsync(PasswordSignIn.TotpSecretName(unlinked.Id), "JBSWY3DPEHPK3PXP");
            var db = s.GetRequiredService<HomePortDb>();
            Assert.True(await DirectoryPasswordCopy.IsKeptOnPromotionAsync(db, await db.Users.SingleAsync(u => u.Id == coAdmin.Id, Cancel), Cancel));
            Assert.True(await DirectoryPasswordCopy.IsAsync(db, await db.Users.SingleAsync(u => u.Id == unlinked.Id, Cancel), _ => Task.FromResult<bool?>(null), Cancel));
            return true;
        });
    }

    [Fact]
    public async Task A_name_that_looks_like_a_field_list_doesnt_show_a_password_was_set()
    {
        var user = await _fixture.AddUserAsync("trick': password, x", "Stored-pass-1", GroupLevels.User, change: u => u.AuthSource = DirectoryIdentity.Provider);
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow, Action = "user.update", Detail = AdminAudit.Describe("User", user.Id, user.Username) });
            await db.SaveChangesAsync(Cancel);
        });

        Assert.True(await _fixture.WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            return await DirectoryPasswordCopy.IsAsync(db, await db.Users.SingleAsync(u => u.Id == user.Id, Cancel), _ => Task.FromResult<bool?>(false), Cancel);
        }));
    }

    [Fact]
    public async Task A_first_directory_link_keeps_a_HomePort_accounts_own_password()
    {
        await UseLdapAsync(LdapSettings.Both);
        var user = await _fixture.AddUserAsync("ownfirst", "Home-pass-1", change: u => u.LastLogin = DateTime.UtcNow);
        _fixture.Ldap.Accounts["ownfirst@corp.test"] = "Directory-pass-2";

        using var viaDirectory = await LoginAsync("ownfirst", "Directory-pass-2");
        using var viaHomePort = await LoginAsync("ownfirst", "Home-pass-1");

        Assert.Equal(HttpStatusCode.OK, viaDirectory.StatusCode);
        Assert.Equal(HttpStatusCode.OK, viaHomePort.StatusCode);
        Assert.False((await _fixture.ReloadAsync(user.Id)).PasswordFromDirectory);
    }

    private Task<HttpResponseMessage> LoginAsync(string username, string password) =>
        SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", username), ("password", password));

    [Fact]
    public async Task An_explicit_local_only_account_never_binds_to_the_directory_even_in_external_mode()
    {
        await UseLdapAsync(LdapSettings.External);
        var user = await _fixture.AddUserAsync("local-only", "Local-pass-1");
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectorySignInDisabled, true), Cancel));
        _fixture.Ldap.Accounts["local-only@corp.test"] = "Directory-pass-2";

        using var local = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "local-only"), ("password", "Local-pass-1"));
        using var directory = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "local-only"), ("password", "Directory-pass-2"));

        Assert.Equal(HttpStatusCode.OK, local.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, directory.StatusCode);
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Name == "local-only@corp.test");
    }

    [Fact]
    public async Task A_name_linked_to_one_directory_account_never_signs_in_to_another()
    {
        await UseLdapAsync(LdapSettings.Both);
        var directory = new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" };
        var owner = await _fixture.AddUserAsync("link-owner", null);
        var bystander = await _fixture.AddUserAsync("shared-name", "Bystander-pass-1");
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "ldap", Issuer = PasswordSignIn.DirectoryIssuer(directory), Subject = "shared-name", UserId = owner.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        _fixture.Ldap.Accounts["shared-name@corp.test"] = "Directory-pass-1";

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "shared-name"), ("password", "Directory-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(bystander.PasswordHash, (await _fixture.ReloadAsync(bystander.Id)).PasswordHash);
    }

    [Fact]
    public async Task Another_directory_name_that_is_an_accounts_email_never_reaches_that_account()
    {
        await UseLdapAsync(LdapSettings.Both);
        _fixture.Ldap.Accounts["jane@corp.test"] = "Jane-pass-1";
        _fixture.Ldap.People["jane"] = new LdapPerson("jane.doe@corp.com", "Jane Doe", null);
        _fixture.Ldap.Accounts["jane.doe@corp.com@corp.test"] = "Other-pass-1";
        using var created = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "jane"), ("password", "Jane-pass-1"));

        // Typing jane's email finds her account, so the directory checks jane's own name and password: another directory
        // person whose sign-in name happens to be her address doesn't get in (Organizr let them in), ordinary or not.
        using var whileOrdinary = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "jane.doe@corp.com"), ("password", "Other-pass-1"));
        using var janeByEmail = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "jane.doe@corp.com"), ("password", "Jane-pass-1"));
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Username == "jane").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Cancel));
        using var afterPromotion = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "jane.doe@corp.com"), ("password", "Other-pass-1"));
        using var jane = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "jane"), ("password", "Jane-pass-1"));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, whileOrdinary.StatusCode);
        Assert.Equal(HttpStatusCode.OK, janeByEmail.StatusCode);
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Name == "jane.doe@corp.com@corp.test");
        Assert.Equal(HttpStatusCode.Unauthorized, afterPromotion.StatusCode);
        Assert.Null(SigninFixture.FindCookie(afterPromotion, AuthSetup.CookieName));
        Assert.Null(SigninFixture.FindCookie(afterPromotion, CompatKeys.CookiePrefix));
        Assert.False(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().ExternalLogins.AnyAsync(l => l.Subject == "jane.doe@corp.com", Cancel)));
        var janeRow = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == "jane", Cancel));
        Assert.False(LocalPasswords.Verify(janeRow, "Other-pass-1", out _));
        Assert.Equal(HttpStatusCode.OK, jane.StatusCode);
    }

    [Theory]
    [InlineData("JDoe", "jdoe", true)]
    [InlineData("jdoe", "jdoe", true)]
    [InlineData("ÄDoe", "ädoe", false)]
    [InlineData("jdoe", "jdoe2", false)]
    public void User_names_compare_like_the_database(string username, string name, bool expected) =>
        Assert.Equal(expected, PasswordSignIn.SameUsername(username, name));

    [Fact]
    public async Task Typing_an_admins_email_as_another_directory_user_does_not_reach_the_admin()
    {
        await UseLdapAsync(LdapSettings.Both);
        _fixture.Ldap.Accounts["jdoe@corp.test"] = "Jdoe-pass-1";
        _fixture.Ldap.People["jdoe"] = new LdapPerson("john@corp.com", "John Doe", null);
        using var first = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "jdoe"), ("password", "Jdoe-pass-1"));
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Username == "jdoe").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Cancel));
        // Someone else whose directory sign-in name happens to be the admin's email address.
        _fixture.Ldap.Accounts["john@corp.com@corp.test"] = "Other-pass-1";

        using var other = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "john@corp.com"), ("password", "Other-pass-1"));
        using var owner = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "jdoe"), ("password", "Jdoe-pass-1"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
        Assert.Null(SigninFixture.FindCookie(other, AuthSetup.CookieName));
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
    }

    [Theory]
    [InlineData(GroupLevels.Admin)]
    [InlineData(GroupLevels.CoAdmin)]
    public async Task A_directory_that_accepts_anything_cannot_take_over_an_admin_account(int group)
    {
        await UseLdapAsync(LdapSettings.Both);
        var name = "boss-" + group;
        var admin = await _fixture.AddUserAsync(name, "Admin-local-1", group);
        // A rogue directory: it accepts this name with any password the attacker likes.
        _fixture.Ldap.Accounts[name + "@corp.test"] = "Attacker-pass-1";

        using var takeover = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", "Attacker-pass-1"));
        using var ownPassword = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", "Admin-local-1"));
        await UseLdapAsync(LdapSettings.External);
        using var takeoverExternal = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", "Attacker-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, takeover.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ownPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, takeoverExternal.StatusCode);
        Assert.Equal(admin.PasswordHash, (await _fixture.ReloadAsync(admin.Id)).PasswordHash);
    }

    [Fact]
    public async Task A_directory_account_made_admin_keeps_signing_in_through_the_same_directory_only()
    {
        await UseLdapAsync(LdapSettings.External);
        _fixture.Ldap.Accounts["promoted@corp.test"] = "Dir-pass-1";
        using var first = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "promoted"), ("password", "Dir-pass-1"));
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Username == "promoted").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Cancel));
        // The directory password changes; as an admin now, the local copy must not follow it.
        _fixture.Ldap.Accounts["promoted@corp.test"] = "Dir-pass-2";

        using var sameDirectory = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "promoted"), ("password", "Dir-pass-2"));
        var admin = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == "promoted", Cancel));
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.External, Hosts = ["ldaps://rogue.example.test"], UserSuffix = "@corp.test" });
        using var otherDirectory = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "promoted"), ("password", "Dir-pass-2"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, sameDirectory.StatusCode);
        Assert.True(LocalPasswords.Verify(admin, "Dir-pass-1", out _));
        Assert.False(LocalPasswords.Verify(admin, "Dir-pass-2", out _));
        Assert.Equal(HttpStatusCode.Unauthorized, otherDirectory.StatusCode);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task External_mode_never_accepts_local_passwords(bool enabled, bool hasHosts)
    {
        await UseLdapAsync(LdapSettings.External);
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings
        {
            Enabled = enabled,
            Mode = LdapSettings.External,
            Hosts = hasHosts ? ["ldaps://dc.corp.test"] : [],
            UserSuffix = "@corp.test",
        });
        var name = "localonly-" + Guid.NewGuid().ToString("N")[..8];
        await _fixture.AddUserAsync(name, "Local-pass-1");

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", "Local-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("User credentials incorrect", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disabled_users_cannot_sign_in()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("disabled-user", "Correct-horse-1", change: u => u.Disabled = true);

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "disabled-user"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Users_can_sign_in_with_their_email_address()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("mail-user", "Correct-horse-1", email: "Mail.User@Example.test");

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "mail.user@example.test"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Two_factor_codes_are_required_checked_and_never_reused()
    {
        await UseSettingsAsync();
        var secret = Totp.NewSecret();
        await AddTwoFactorUserAsync("totp-user", secret);
        var ip = SigninFixture.NewIp();
        var code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));

        using var noCode = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", "totp-user"), ("password", "Correct-horse-1"));
        using var wrongCode = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", "totp-user"), ("password", "Correct-horse-1"), ("tfaCode", code == "000000" ? "111111" : "000000"));
        using var rightCode = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", "totp-user"), ("password", "Correct-horse-1"), ("tfaCode", code));
        using var replayed = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), ip, ("username", "totp-user"), ("password", "Correct-horse-1"), ("tfaCode", code));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, noCode.StatusCode);
        Assert.Equal("""{"response":{"result":"warning","message":"2FA Code Needed","data":null}}""", await noCode.Content.ReadAsStringAsync(Cancel));
        Assert.Null(SigninFixture.FindCookie(noCode, AuthSetup.CookieName));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongCode.StatusCode);
        Assert.Contains("Wrong 2FA", await wrongCode.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, rightCode.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replayed.StatusCode);
        Assert.Contains("used already", await replayed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Null(SigninFixture.FindCookie(replayed, AuthSetup.CookieName));
    }

    [Fact]
    public async Task A_code_used_already_is_called_that_and_doesnt_count_towards_the_lockout()
    {
        await UseSettingsAsync(s => s.MaxLoginAttempts = 2);
        var secret = Totp.NewSecret();
        await AddTwoFactorUserAsync("totp-again", secret);
        var ip = SigninFixture.NewIp();
        var code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));

        async Task<string> TryAsync(string typed)
        {
            using var client = _fixture.Factory.AnonymousClient();
            using var step1 = await SigninFixture.PostSignInPageAsync(client, ip, string.Empty, "signin", ("Username", "totp-again"), ("Password", "Correct-horse-1"));
            var html = await step1.Content.ReadAsStringAsync(Cancel);
            using var step2 = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", typed));
            return step2.StatusCode == HttpStatusCode.Redirect ? "in" : await step2.Content.ReadAsStringAsync(Cancel);
        }

        Assert.Equal("in", await TryAsync(code));
        for (var i = 0; i < 4; i++)
        {
            Assert.Contains("That code was used already.", await TryAsync(code), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_page_asks_for_the_code_and_accepts_a_recovery_code_once()
    {
        await UseSettingsAsync();
        var user = await AddTwoFactorUserAsync("totp-page", Totp.NewSecret(), ["abcde-fghjk"]);
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        using var step1 = await SigninFixture.PostSignInPageAsync(client, ip, "?rd=%2Fadmin", "signin", ("Username", "totp-page"), ("Password", "Correct-horse-1"));
        var html = await step1.Content.ReadAsStringAsync(Cancel);
        var pendingKey = PendingKey().Match(html).Groups[1].Value;
        using var step2 = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin?rd=%2Fadmin", UriKind.Relative), html, "signin-2fa", ("PendingKey", pendingKey), ("Code", "ABCDE-FGHJK"));

        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.Null(SigninFixture.FindCookie(step1, AuthSetup.CookieName));
        Assert.DoesNotContain("Correct-horse-1", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, step2.StatusCode);
        Assert.Equal("/admin", Target(step2));
        Assert.NotNull(SigninFixture.FindCookie(step2, AuthSetup.CookieName));
        Assert.Equal(string.Empty, (await _fixture.ReloadAsync(user.Id)).TotpRecoveryCodes);
    }

    [Fact]
    public async Task Signed_in_hooks_get_the_method_and_password()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("hooked", "Correct-horse-1");
        var seen = new List<(string User, string Method, string? Password)>();
        _fixture.Factory.Services.GetRequiredService<SignInHooks>().OnSignedIn((e, _) =>
        {
            lock (seen)
            {
                seen.Add((e.User.Username, e.Method, e.Password));
            }

            return Task.CompletedTask;
        });

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "hooked"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(("hooked", "local", (string?)"Correct-horse-1"), seen);
    }

    [Fact]
    public async Task Two_factor_can_be_set_up_from_the_account_page()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("enroller", "Correct-horse-1");
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var ip = SigninFixture.NewIp();
        var url = new Uri("/account/security", UriKind.Relative);

        var page = await client.GetStringAsync(url, Cancel);
        using var started = await SigninFixture.PostFormAsync(client, ip, url, page, "totp-start", ("StartPassword", "Correct-horse-1"));
        var enrollHtml = await started.Content.ReadAsStringAsync(Cancel);
        var secret = EnrollKey().Match(enrollHtml).Groups[1].Value;
        var token = EnrollToken().Match(enrollHtml).Groups[1].Value;
        using var confirmed = await SigninFixture.PostFormAsync(client, ip, url, enrollHtml, "totp-confirm",
            ("EnrollToken", WebUtility.HtmlDecode(token)), ("ConfirmCode", Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow))));
        var done = await confirmed.Content.ReadAsStringAsync(Cancel);

        Assert.Contains("data:image/png;base64,", enrollHtml, StringComparison.Ordinal);
        Assert.Equal(10, RecoveryCode().Count(WebUtility.HtmlDecode(done)));
        var saved = await _fixture.ReloadAsync(user.Id);
        Assert.Equal(secret, await _fixture.WithScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(user.Id), Cancel)));
        Assert.Equal(10, saved.TotpRecoveryCodes!.Split(' ').Length);
    }

    [Fact]
    public async Task The_account_menu_sign_out_form_ends_the_session_and_clears_the_compat_cookie()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("leaver", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        using var signedIn = await SigninFixture.CompatLoginAsync(client, ip, ("username", "leaver"), ("password", "Correct-horse-1"));

        var page = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Cancel);
        var form = SignOutForm().Match(page);
        using var response = await SigninFixture.PostFormAsync(client, ip, new Uri("/signout", UriKind.Relative), form.Value, "unused");

        Assert.True(form.Success, "The account menu has no sign-out form with an antiforgery token");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(SigninFixture.SetCookies(response), c => c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal) && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.Ordinal));
        Assert.True((await SessionOfAsync(user.Id)).Revoked);
    }

    [Fact]
    public async Task Typing_the_email_instead_of_the_user_name_counts_against_the_same_lockout()
    {
        await UseSettingsAsync(s => s.MaxLoginAttempts = 4);
        await _fixture.AddUserAsync("two-names", "Correct-horse-1", email: "two.names@example.test");
        var statuses = new List<HttpStatusCode>();
        foreach (var name in new[] { "two-names", "two.names@example.test", "TWO-NAMES", "two.names@example.test" })
        {
            using var attempt = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", "wrong"));
            statuses.Add(attempt.StatusCode);
        }

        using var correct = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "two-names"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.Forbidden, statuses[^1]);
        Assert.Equal(HttpStatusCode.Forbidden, correct.StatusCode);
    }

    [Fact]
    public async Task An_unreadable_totp_secret_refuses_sign_in()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("broken-2fa", "Correct-horse-1");
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Secrets.Add(new Secret { Name = PasswordSignIn.TotpSecretName(user.Id), ProtectedValue = "not-decryptable-with-these-keys", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        using var noCode = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "broken-2fa"), ("password", "Correct-horse-1"));
        using var anyCode = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "broken-2fa"), ("password", "Correct-horse-1"), ("tfaCode", "123456"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, noCode.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, anyCode.StatusCode);
        Assert.Null(SigninFixture.FindCookie(anyCode, AuthSetup.CookieName));
        Assert.Contains(_fixture.Factory.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains($"User {user.Id} has two-factor sign-in", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recovery_codes_still_work_when_the_totp_secret_is_unreadable()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("broken-2fa-recovery", "Correct-horse-1", change: u => u.TotpRecoveryCodes = Totp.HashRecoveryCodes(["ggggg-hhhhh"]));
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Secrets.Add(new Secret { Name = PasswordSignIn.TotpSecretName(user.Id), ProtectedValue = "not-decryptable-with-these-keys", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        using var recovered = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "broken-2fa-recovery"), ("password", "Correct-horse-1"), ("tfaCode", "ggggg-hhhhh"));
        using var again = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "broken-2fa-recovery"), ("password", "Correct-horse-1"), ("tfaCode", "ggggg-hhhhh"));

        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
    }

    [Fact]
    public async Task A_malformed_totp_secret_falls_back_to_recovery_codes()
    {
        await UseSettingsAsync();
        var user = await AddTwoFactorUserAsync("malformed-2fa", "not base32: 0189!", ["mmmmm-nnnnn"]);

        using var totp = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "malformed-2fa"), ("password", "Correct-horse-1"), ("tfaCode", "123456"));
        using var recovered = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "malformed-2fa"), ("password", "Correct-horse-1"), ("tfaCode", "mmmmm-nnnnn"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, totp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Contains(_fixture.Factory.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains($"User {user.Id} has two-factor sign-in but its TOTP secret isn't valid base32", StringComparison.Ordinal));
        Assert.DoesNotContain(_fixture.Factory.Logs.Entries, e => e.Message.Contains("not base32", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_sign_in_page_says_an_unusable_totp_secret_only_takes_recovery_codes()
    {
        await UseSettingsAsync();
        await AddTwoFactorUserAsync("malformed-2fa-page", "not base32: 0189!", ["ppppp-qqqqq"]);
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        using var step1 = await SigninFixture.PostSignInPageAsync(client, ip, string.Empty, "signin", ("Username", "malformed-2fa-page"), ("Password", "Correct-horse-1"));
        var html = await step1.Content.ReadAsStringAsync(Cancel);
        using var totp = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", "123456"));
        var totpHtml = await totp.Content.ReadAsStringAsync(Cancel);
        using var recovered = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), totpHtml, "signin-2fa", ("PendingKey", PendingKey().Match(totpHtml).Groups[1].Value), ("Code", "ppppp-qqqqq"));

        Assert.Equal(HttpStatusCode.OK, totp.StatusCode);
        Assert.Contains("Codes from your authenticator app can't be checked for this account. Enter one of your recovery codes", WebUtility.HtmlDecode(totpHtml), StringComparison.Ordinal);
        Assert.NotNull(SigninFixture.FindCookie(recovered, AuthSetup.CookieName));
    }

    [Fact]
    public async Task A_late_confirmation_asks_to_start_again_instead_of_failing()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("late-enroller", "Correct-horse-1");
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var url = new Uri("/account/security", UriKind.Relative);
        var page = await client.GetStringAsync(url, Cancel);

        using var late = await SigninFixture.PostFormAsync(client, SigninFixture.NewIp(), url, page, "totp-confirm", ("EnrollToken", "expired-or-tampered"), ("ConfirmCode", "123456"));
        var html = await late.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        Assert.Contains("That took too long. Please start again.", html, StringComparison.Ordinal);
        Assert.Contains("Set up two-factor sign-in", html, StringComparison.Ordinal);
        Assert.False(await _fixture.WithScopeAsync(s => s.GetRequiredService<SecretStore>().ExistsAsync(PasswordSignIn.TotpSecretName(user.Id), Cancel)));
    }

    [Fact]
    public async Task A_directory_sign_in_uses_one_settings_snapshot_even_if_they_change_meanwhile()
    {
        await UseLdapAsync(LdapSettings.Both);
        var original = new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" };
        var changed = new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://other.example.test"], BaseDn = "DC=other", UserSuffix = "@corp.test" };
        _fixture.Ldap.Accounts["snapshot@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.DuringBind = () => _fixture.SaveAsync(LdapSettings.Section, changed);

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "snapshot"), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The sign-in's own bind; hooks that run afterwards (the directory photo) may bind again with the new settings.
        Assert.Equal("ldaps://dc.corp.test", _fixture.Ldap.BoundHosts[_fixture.Ldap.Binds.FindLastIndex(b => b.Name == "snapshot@corp.test")]);
        var issuer = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().ExternalLogins.Where(l => l.Subject == "snapshot").Select(l => l.Issuer).SingleAsync(Cancel));
        Assert.Equal(PasswordSignIn.DirectoryIssuer(original), issuer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_directory_account_whose_email_belongs_to_someone_else_is_refused(bool reportsAlicesUsername)
    {
        await UseLdapAsync(LdapSettings.Both);
        var alice = "alice-" + Guid.NewGuid().ToString("N")[..6];
        await _fixture.AddUserAsync(alice, "Alice-pass-1", email: alice + "@corp.com");
        var bob = "bob-" + Guid.NewGuid().ToString("N")[..6];
        _fixture.Ldap.Accounts[bob + "@corp.test"] = "Bob-pass-1";
        _fixture.Ldap.People[bob] = new LdapPerson(reportsAlicesUsername ? alice : alice + "@corp.com", "Bob", null);

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", bob), ("password", "Bob-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AnyAsync(u => u.Username == bob, Cancel)));
        Assert.True(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.Action == "signin.directory-collision", Cancel)));
    }

    [Fact]
    public async Task A_password_reset_between_the_two_factors_voids_the_challenge()
    {
        await UseSettingsAsync();
        var user = await AddTwoFactorUserAsync("reset-midway", Totp.NewSecret(), ["kkkkk-mmmmm"]);
        var key = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        using var step1 = await SigninFixture.PostSignInPageAsync(client, ip, string.Empty, "signin", ("Username", "reset-midway"), ("Password", "Correct-horse-1"));
        var html = await step1.Content.ReadAsStringAsync(Cancel);
        using var reset = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v2/users/{user.Id}", UriKind.Relative))
        {
            Content = new StringContent("""{"password":"Brand-new-pass-1"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        reset.Headers.Add("Token", key);
        using var resetResponse = await _fixture.Factory.AnonymousClient().SendAsync(reset, Cancel);
        using var step2 = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", "kkkkk-mmmmm"));

        Assert.Equal(HttpStatusCode.OK, resetResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, step2.StatusCode);
        Assert.Contains("That took too long. Please sign in again.", await step2.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Null(SigninFixture.FindCookie(step2, AuthSetup.CookieName));
        // The recovery code wasn't spent on the void challenge.
        Assert.NotEqual(string.Empty, (await _fixture.ReloadAsync(user.Id)).TotpRecoveryCodes);
    }

    [Fact]
    public async Task Only_one_of_two_racing_enrollments_turns_two_factor_on()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("double-enroller", "Correct-horse-1");
        using var first = await _fixture.Factory.SignedInClientAsync(user);
        using var second = await _fixture.Factory.SignedInClientAsync(user);
        var url = new Uri("/account/security", UriKind.Relative);

        async Task<Func<Task<string>>> StartAsync(HttpClient client)
        {
            var ip = SigninFixture.NewIp();
            using var started = await SigninFixture.PostFormAsync(client, ip, url, await client.GetStringAsync(url, Cancel), "totp-start", ("StartPassword", "Correct-horse-1"));
            var html = await started.Content.ReadAsStringAsync(Cancel);
            var secret = EnrollKey().Match(html).Groups[1].Value;
            var token = WebUtility.HtmlDecode(EnrollToken().Match(html).Groups[1].Value);
            return async () =>
            {
                using var confirmed = await SigninFixture.PostFormAsync(client, ip, url, html, "totp-confirm", ("EnrollToken", token), ("ConfirmCode", Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow))));
                return await confirmed.Content.ReadAsStringAsync(Cancel);
            };
        }

        var confirmFirst = await StartAsync(first);
        var confirmSecond = await StartAsync(second);
        var results = await Task.WhenAll(confirmFirst(), confirmSecond());

        Assert.Single(results, html => html.Contains("Keep these recovery codes", StringComparison.Ordinal));
        Assert.Single(results, html => html.Contains("Two-factor sign-in is already on.", StringComparison.Ordinal));
        Assert.Equal(10, (await _fixture.ReloadAsync(user.Id)).TotpRecoveryCodes!.Split(' ').Length);
    }

    [Fact]
    public async Task A_cross_site_request_cannot_trigger_the_compat_logout()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("image-victim", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();
        using var signedIn = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "image-victim"), ("password", "Correct-horse-1"));

        using var image = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/logout", UriKind.Relative));
        image.Headers.Add("Sec-Fetch-Site", "cross-site");
        image.Headers.Add("Sec-Fetch-Dest", "image");
        using var response = await client.SendAsync(image, Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(SigninFixture.SetCookies(response));
        Assert.False((await SessionOfAsync(user.Id)).Revoked);
    }

    [Fact]
    public async Task A_stamp_change_just_before_the_code_is_used_refuses_it()
    {
        await UseSettingsAsync();
        var secret = Totp.NewSecret();
        var user = await AddTwoFactorUserAsync("stamp-race-code", secret, ["nnnnn-ppppp"]);
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var tracked = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
        var stamp = tracked.SecurityStamp;
        var http = NewContext(scope.ServiceProvider);

        // A password reset commits after the page compared stamps but before the code is used.
        await _fixture.Factory.UpdateAsync(other => other.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "rotated"), Cancel));
        var signIn = scope.ServiceProvider.GetRequiredService<PasswordSignIn>();
        var withCode = await signIn.CheckTwoFactorAsync(http, new SigninSettings(), tracked, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)), stamp, Cancel);
        var withRecovery = await signIn.CheckTwoFactorAsync(http, new SigninSettings(), tracked, "nnnnn-ppppp", stamp, Cancel);

        Assert.Equal(SignInStatus.Failed, withCode);
        Assert.Equal(SignInStatus.Failed, withRecovery);
        var after = await _fixture.ReloadAsync(user.Id);
        Assert.Null(after.TotpLastStep);
        Assert.Single(after.TotpRecoveryCodes!.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task A_stamp_change_between_the_code_and_the_session_revokes_the_new_session()
    {
        await UseSettingsAsync();
        var user = await _fixture.AddUserAsync("stamp-race-session", "Correct-horse-1");
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var tracked = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
        var stamp = tracked.SecurityStamp;
        var signIn = scope.ServiceProvider.GetRequiredService<PasswordSignIn>();
        var check = new PasswordCheck(SignInStatus.Success, tracked, PasswordSignIn.LocalMethod);

        // "Sign out everywhere" commits after the code was accepted.
        await _fixture.Factory.UpdateAsync(other => other.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "rotated"), Cancel));
        var refused = await signIn.CompleteAsync(NewContext(scope.ServiceProvider), new SigninSettings(), check, "Correct-horse-1", false, Cancel, stamp);
        var allowed = await signIn.CompleteAsync(NewContext(scope.ServiceProvider), new SigninSettings(), check, "Correct-horse-1", false, Cancel, "rotated");

        Assert.False(refused);
        Assert.True(allowed);
        var sessions = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.Where(x => x.UserId == user.Id).OrderBy(x => x.Created).Select(x => x.Revoked).ToListAsync(Cancel));
        Assert.Equal([true, false], sessions);
    }

    private static DefaultHttpContext NewContext(IServiceProvider services)
    {
        var http = new DefaultHttpContext { RequestServices = services };
        http.Connection.RemoteIpAddress = IPAddress.Parse(SigninFixture.NewIp());
        http.Request.Host = new HostString("localhost");
        return http;
    }

    [Theory]
    [InlineData(LdapSettings.External)]
    [InlineData(LdapSettings.Both)]
    public async Task Directory_links_follow_a_change_of_servers(string mode)
    {
        await UseLdapAsync(mode);
        var ordinary = "mover-" + Guid.NewGuid().ToString("N")[..6];
        var boss = "boss-mover-" + Guid.NewGuid().ToString("N")[..6];
        _fixture.Ldap.Accounts[ordinary + "@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.Accounts[boss + "@corp.test"] = "Dir-pass-1";
        using (var first = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", ordinary), ("password", "Dir-pass-1")))
        using (var second = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", boss), ("password", "Dir-pass-1")))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Username == boss).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Cancel));
        // The directory moves to new servers without going through the settings page.
        var moved = new LdapSettings { Enabled = true, Mode = mode, Hosts = ["ldaps://dc-new.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" };
        await _fixture.SaveAsync(LdapSettings.Section, moved);

        using var ordinaryAfterMove = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", ordinary), ("password", "Dir-pass-1"));
        using var bossAfterMove = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", boss), ("password", "Dir-pass-1"));
        // An admin saving the new servers vouches for them: the links move with the settings.
        await _fixture.WithScopeAsync(s => DirectoryLinks.MoveToIssuerAsync(
            s.GetRequiredService<HomePortDb>(),
            PasswordSignIn.DirectoryIssuer(new LdapSettings { Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test" }),
            PasswordSignIn.DirectoryIssuer(moved),
            DateTime.UtcNow,
            Cancel));
        using var bossAfterSave = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", boss), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.OK, ordinaryAfterMove.StatusCode);
        // Before the move is vouched for, the admin only gets in with their own local password (both) or not at all (external).
        Assert.Equal(mode == LdapSettings.Both ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, bossAfterMove.StatusCode);
        Assert.Equal(HttpStatusCode.OK, bossAfterSave.StatusCode);
        var links = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().ExternalLogins
            .Where(l => l.Provider == "ldap" && (l.Subject == ordinary || l.Subject == boss)).Select(l => l.Issuer).ToListAsync(Cancel));
        Assert.Equal(2, links.Count);
        Assert.All(links, issuer => Assert.Equal(PasswordSignIn.DirectoryIssuer(moved), issuer));
    }

    [Fact]
    public async Task Editing_your_own_email_keeps_a_directory_admin_signing_in_through_the_directory()
    {
        // The directory doesn't manage the address here, so its owner may change it.
        await UseLdapAsync(LdapSettings.External, ldap => ldap.Attributes.NotSynced = ["Email"]);
        var name = "self-editor-" + Guid.NewGuid().ToString("N")[..6];
        _fixture.Ldap.Accounts[name + "@corp.test"] = "Dir-pass-1";
        using (var created = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", "Dir-pass-1")))
        {
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        }

        var user = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == name, Cancel));
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Cancel));
        using (var self = await _fixture.Factory.SignedInClientAsync(user))
        using (var edit = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v2/users/{user.Id}", UriKind.Relative))
        {
            Content = new StringContent("""{"email":"my.new.address@example.test","current_password":"Dir-pass-1"}""", System.Text.Encoding.UTF8, "application/json"),
        })
        using (var edited = await self.SendAsync(edit, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        }

        using var signIn = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", "Dir-pass-1"));

        var after = await _fixture.ReloadAsync(user.Id);
        Assert.Equal(("ldap", false), (after.AuthSource, after.IdentifiersTrusted));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    [Fact]
    public async Task Locked_accounts_cannot_sign_in_with_a_password_on_either_route()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("locked-local", "Correct-horse-1", change: u => u.Locked = true);

        using var compat = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "locked-local"), ("password", "Correct-horse-1"));
        using var page = await SigninFixture.PostSignInPageAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), string.Empty, "signin", ("Username", "locked-local"), ("Password", "Correct-horse-1"));
        await UseLdapAsync(LdapSettings.Both);
        await _fixture.AddUserAsync("locked-dir", null, change: u => u.Locked = true);
        _fixture.Ldap.Accounts["locked-dir@corp.test"] = "Dir-pass-1";
        using var directory = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "locked-dir"), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, compat.StatusCode);
        Assert.Contains("That user name and password didn&#x27;t work.", await page.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Null(SigninFixture.FindCookie(page, AuthSetup.CookieName));
        Assert.Equal(HttpStatusCode.Unauthorized, directory.StatusCode);
        Assert.True((await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.SingleAsync(u => u.Username == "locked-local", Cancel))).Locked);
    }

    [Fact]
    public async Task A_reset_during_a_failed_bind_refuses_the_old_local_password()
    {
        await UseLdapAsync(LdapSettings.Both);
        var user = await _fixture.AddUserAsync("stale-local", "Old-pass-1");
        // The directory doesn't know this password; while it answers, an admin resets the account's password.
        _fixture.Ldap.DuringBind = () => _fixture.Factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
            row.PasswordHash = LocalPasswords.Hash(row, "Reset-pass-1");
            row.RotateSecurityStamp();
            await db.SaveChangesAsync(Cancel);
        });

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "stale-local"), ("password", "Old-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.AnyAsync(x => x.UserId == user.Id && !x.Revoked, Cancel)));
        Assert.Null(SigninFixture.FindCookie(response, CompatKeys.CookiePrefix));
    }

    [Fact]
    public async Task A_promotion_during_the_directory_bind_applies_the_admin_rules()
    {
        await UseLdapAsync(LdapSettings.Both);
        var user = await _fixture.AddUserAsync("promoted-midway", "Local-pass-1");
        _fixture.Ldap.Accounts["promoted-midway@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.DuringBind = () => _fixture.Factory.UpdateAsync(db =>
            db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Cancel));

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "promoted-midway"), ("password", "Dir-pass-1"));

        // Now an admin without a primary directory link: the directory can't sign in to it, and the directory password
        // isn't its local one.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().ExternalLogins.AnyAsync(l => l.UserId == user.Id, Cancel)));
        Assert.True(LocalPasswords.Verify(await _fixture.ReloadAsync(user.Id), "Local-pass-1", out _));
    }

    [Fact]
    public async Task A_password_reset_during_the_directory_bind_wins()
    {
        await UseLdapAsync(LdapSettings.Both);
        var user = await _fixture.AddUserAsync("reset-midway-bind", "Old-pass-1");
        _fixture.Ldap.Accounts["reset-midway-bind@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.DuringBind = () => _fixture.Factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
            row.PasswordHash = LocalPasswords.Hash(row, "Reset-pass-1");
            row.RotateSecurityStamp();
            await db.SaveChangesAsync(Cancel);
        });

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "reset-midway-bind"), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var after = await _fixture.ReloadAsync(user.Id);
        Assert.True(LocalPasswords.Verify(after, "Reset-pass-1", out _));
        Assert.False(LocalPasswords.Verify(after, "Dir-pass-1", out _));
    }

    [Fact]
    public void Single_sign_on_buttons_carry_one_local_rd()
    {
        var local = HomePort.Web.Components.Portal.SignIn.ButtonUrl("/api/v2/oidc/entra/authorize?rd=%2Fold&x=1", "/tabs/1?view=full");
        var external = HomePort.Web.Components.Portal.SignIn.ButtonUrl("/api/v2/oidc/entra/authorize", "https://sonarr.example.com/calendar?week=2");
        var home = HomePort.Web.Components.Portal.SignIn.ButtonUrl("/api/v2/oidc/entra/authorize?rd=%2Fold", "/");

        Assert.Equal("/api/v2/oidc/entra/authorize?x=1&rd=%2Ftabs%2F1%3Fview%3Dfull", local);
        var rd = Assert.Single(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri("http://h" + external).Query)["rd"]);
        Assert.Equal("/signin/continue?rd=https%3A%2F%2Fsonarr.example.com%2Fcalendar%3Fweek%3D2", rd);
        Assert.Equal("/api/v2/oidc/entra/authorize?rd=%2Fold", home);
    }

    [Fact]
    public async Task Only_admins_can_reset_someones_two_factor_sign_in()
    {
        await UseSettingsAsync();
        var target = await AddTwoFactorUserAsync("lost-phone", Totp.NewSecret(), ["iiiii-jjjjj"]);
        using var admin = await _fixture.Factory.SignedInClientAsync(await _fixture.AddUserAsync("reset-admin", null, GroupLevels.Admin));
        using var coAdmin = await _fixture.Factory.SignedInClientAsync(await _fixture.AddUserAsync("reset-coadmin", null, GroupLevels.CoAdmin));
        var url = new Uri(TwoFactorReset.PathFor(target.Id), UriKind.Relative);

        using var byCoAdmin = await SigninFixture.PostFormAsync(coAdmin, SigninFixture.NewIp(), url, await coAdmin.GetStringAsync(new Uri("/account/security", UriKind.Relative), Cancel), "unused");
        using var withoutToken = await admin.PostAsync(url, null, Cancel);
        var stillOn = await _fixture.WithScopeAsync(s => s.GetRequiredService<SecretStore>().ExistsAsync(PasswordSignIn.TotpSecretName(target.Id), Cancel));
        using var byAdmin = await SigninFixture.PostFormAsync(admin, SigninFixture.NewIp(), url, await admin.GetStringAsync(new Uri("/account/security", UriKind.Relative), Cancel), "unused");
        using var signIn = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "lost-phone"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.Forbidden, byCoAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);
        Assert.True(stillOn);
        Assert.Equal(HttpStatusCode.NoContent, byAdmin.StatusCode);
        Assert.False(await _fixture.WithScopeAsync(s => s.GetRequiredService<SecretStore>().ExistsAsync(PasswordSignIn.TotpSecretName(target.Id), Cancel)));
        var reset = await _fixture.ReloadAsync(target.Id);
        Assert.Null(reset.TotpRecoveryCodes);
        Assert.Null(reset.TotpLastStep);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        Assert.True(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.Action == "user.2fa.reset" && a.Username == "reset-admin", Cancel)));
    }

    [Fact]
    public async Task The_same_totp_code_works_only_once_even_in_parallel()
    {
        await UseSettingsAsync();
        var secret = Totp.NewSecret();
        await AddTwoFactorUserAsync("racer", secret);
        var code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "racer"), ("password", "Correct-horse-1"), ("tfaCode", code))));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task A_recovery_code_works_only_once_even_in_parallel_and_others_still_work()
    {
        await UseSettingsAsync();
        string[] others = ["ccccc-ddddd", "eeeee-fffff"];
        var user = await AddTwoFactorUserAsync("recovery-racer", Totp.NewSecret(), ["aaaaa-bbbbb", .. others]);

        var sameCode = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "recovery-racer"), ("password", "Correct-horse-1"), ("tfaCode", "aaaaa-bbbbb"))));
        var otherCodes = await Task.WhenAll(others.Select(code =>
            SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "recovery-racer"), ("password", "Correct-horse-1"), ("tfaCode", code))));

        Assert.Single(sameCode, r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(otherCodes, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(string.Empty, (await _fixture.ReloadAsync(user.Id)).TotpRecoveryCodes);
        foreach (var response in sameCode.Concat(otherCodes))
        {
            response.Dispose();
        }
    }

    [Theory]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Origin", "null")]
    [InlineData("Origin", "https://localhost")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    public async Task Cross_origin_browsers_cannot_post_a_login(string header, string value)
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("csrf-" + Guid.NewGuid().ToString("N")[..8], "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/login", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent([new("username", "attacker-chosen"), new("password", "whatever")]),
        };
        request.Headers.Add(header, value);

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Not authorized for current Route: /api/v2/login", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Same_origin_browsers_and_scripts_can_post_a_login()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("same-origin", "Correct-horse-1");
        using var client = _fixture.Factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/login", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent([new("username", "same-origin"), new("password", "Correct-horse-1")]),
        };
        request.Headers.Add("Origin", "http://localhost");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");

        using var browser = await client.SendAsync(request, Cancel);
        using var script = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "same-origin"), ("password", "Correct-horse-1"));

        Assert.Equal(HttpStatusCode.OK, browser.StatusCode);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
    }

    [Fact]
    public async Task Compat_cookies_are_host_only_unless_a_cookie_domain_is_configured()
    {
        await UseSettingsAsync();
        await _fixture.AddUserAsync("cookie-scope", "Correct-horse-1");
        using var shared = new HomePortFactory { Settings = [("HomePort:CookieDomain", ".example.test")] };
        await using (var scope = shared.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var other = new User { Username = "cookie-scope", Created = DateTime.UtcNow };
            other.PasswordHash = LocalPasswords.Hash(other, "Correct-horse-1");
            db.Users.Add(other);
            await db.SaveChangesAsync(Cancel);
        }

        using var hostOnly = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "cookie-scope"), ("password", "Correct-horse-1"));
        using var sharedClient = shared.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var withDomain = await SigninFixture.CompatLoginAsync(sharedClient, SigninFixture.NewIp(), ("username", "cookie-scope"), ("password", "Correct-horse-1"));

        var hostOnlyCookies = SigninFixture.SetCookies(hostOnly).Where(c => c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal)).ToList();
        var sharedCookies = SigninFixture.SetCookies(withDomain).Where(c => c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal)).ToList();
        Assert.Single(hostOnlyCookies);
        Assert.DoesNotContain("domain=", hostOnlyCookies[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, sharedCookies.Count);
        Assert.Contains(sharedCookies, c => c.Contains("domain=.example.test", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sharedCookies, c => c.Contains("domain=localhost", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Saving_the_cookie_uuid_keeps_other_compat_settings()
    {
        await _fixture.WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            var row = await db.Settings.FindAsync(["compat"], Cancel);
            if (row is null)
            {
                db.Settings.Add(new SettingsSection { Name = "compat", Json = """{"forwardAuthRedirect":true}""", Updated = DateTime.UtcNow });
            }
            else
            {
                row.Json = """{"forwardAuthRedirect":true}""";
            }

            await db.SaveChangesAsync(Cancel);
            return true;
        });

        var cookieName = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));
        var json = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Settings.Where(x => x.Name == "compat").Select(x => x.Json).SingleAsync(Cancel));

        Assert.StartsWith(CompatKeys.CookiePrefix, cookieName, StringComparison.Ordinal);
        Assert.Contains("\"forwardAuthRedirect\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"uuid\":", json, StringComparison.Ordinal);
    }

    // Blazor redirects with an absolute URL on HomePort's own host; compare the path for those.
    private static string Target(HttpResponseMessage response) =>
        response.Headers.Location is { IsAbsoluteUri: true, Host: "localhost" } local ? local.PathAndQuery : response.Headers.Location!.OriginalString;

    // Every test starts from default sign-in settings and no directory, whatever ran before it.
    private async Task UseSettingsAsync(Action<SigninSettings>? change = null)
    {
        var settings = new SigninSettings();
        change?.Invoke(settings);
        await _fixture.SaveAsync(SigninSettings.Section, settings);
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings());
        _fixture.Ldap.Outage = null;
        _fixture.Ldap.DuringBind = null;
    }

    private async Task UseLdapAsync(string mode, Action<LdapSettings>? change = null)
    {
        await UseSettingsAsync();
        var ldap = new LdapSettings { Enabled = true, Mode = mode, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" };
        change?.Invoke(ldap);
        await _fixture.SaveAsync(LdapSettings.Section, ldap);
    }

    private async Task<User> AddTwoFactorUserAsync(string name, string secret, IEnumerable<string>? recoveryCodes = null)
    {
        var user = await _fixture.AddUserAsync(name, "Correct-horse-1", change: u => u.TotpRecoveryCodes = Totp.HashRecoveryCodes(recoveryCodes ?? []));
        await _fixture.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), secret);
            return true;
        });
        return user;
    }

    private Task<Session> SessionOfAsync(int userId) =>
        _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.OrderByDescending(x => x.Created).FirstAsync(x => x.UserId == userId, Cancel));

    private static Regex RememberBox(bool ticked) => ticked
        ? new Regex("<input type=\"checkbox\" name=\"Remember\" value=\"true\" checked", RegexOptions.None, TimeSpan.FromSeconds(1))
        : new Regex("<input type=\"checkbox\" name=\"Remember\" value=\"true\" />", RegexOptions.None, TimeSpan.FromSeconds(1));

    [GeneratedRegex("<form method=\"post\" action=\"/signout\"[^>]*>.*?</form>", RegexOptions.Singleline)]
    private static partial Regex SignOutForm();

    [GeneratedRegex("name=\"PendingKey\" value=\"([^\"]+)\"")]
    private static partial Regex PendingKey();

    [GeneratedRegex("<span class=\"hp-account-key\"[^>]*>([A-Z2-7]+)</span>")]
    private static partial Regex EnrollKey();

    [GeneratedRegex("name=\"EnrollToken\" value=\"([^\"]+)\"")]
    private static partial Regex EnrollToken();

    [GeneratedRegex("(?<=[>\n])[a-z2-9]{5}-[a-z2-9]{5}(?=[<\n])")]
    private static partial Regex RecoveryCode();
}
