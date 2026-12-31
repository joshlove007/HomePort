using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Admin.Oidc;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The Local account: only its own page signs it in, always with a code, and nothing locks it out or links it.</summary>
public sealed class LocalAccountTests : IDisposable
{
    private const string Name = "rescue";
    private const string Password = "Correct-horse-1";

    private static readonly Uri Page = new(LocalAccount.SignInPath, UriKind.Relative);

    // One of its own per test: how often tries fail is counted for everyone together.
    private readonly SigninFixture _fixture = new();
    private readonly string _secret = Totp.NewSecret();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task Its_own_page_signs_it_in_with_a_code_and_says_so_in_the_audit_log()
    {
        var (user, _) = await CreateAsync();
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await SignInAsync(client, SigninFixture.NewIp(), Name.ToUpperInvariant(), Password, CurrentCode());

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/admin", UriKind.Relative), Ct)).StatusCode);
        var (session, audit) = await _fixture.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            return (await db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct), await db.AuditLog.SingleAsync(a => a.Action == LocalAccount.UsedAction, Ct));
        });
        Assert.Equal(LocalAccount.Method, session.Method);
        Assert.True(session.Expires - session.Created <= TimeSpan.FromDays(1));
        Assert.Equal((user.Id, session.Id), (audit.UserId!.Value, audit.SessionId));
    }

    [Theory]
    [InlineData(LdapSettings.External)]
    [InlineData("both")]
    public async Task Everywhere_else_its_name_is_unknown_also_to_a_directory_that_accepts_it(string mode)
    {
        var (user, _) = await CreateAsync();
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings { Mode = mode, Enabled = true, Hosts = ["ldap://dc.example.test"], BaseDn = "dc=example,dc=test" });
        _fixture.Ldap.Accounts[Name] = Password;
        using var client = _fixture.Factory.AnonymousClient();

        using var api = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", Name), ("password", Password), ("tfaCode", CurrentCode()));
        using var page = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", Name), ("Password", Password));

        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        var html = await page.Content.ReadAsStringAsync(Ct);
        // Asking for a code would tell the password was right.
        Assert.DoesNotContain("PendingKey", html, StringComparison.Ordinal);
        Assert.Contains("work", html, StringComparison.Ordinal);
        await CountsAsync(user.Id, sessions: 0, links: 0);

        using var own = await SignInAsync(client, SigninFixture.NewIp(), Name, Password, CurrentCode());
        Assert.Equal(HttpStatusCode.Redirect, own.StatusCode);
    }

    [Fact]
    public async Task Every_wrong_answer_looks_the_same_and_a_right_password_with_a_wrong_code_is_noted()
    {
        var (user, recovery) = await CreateAsync();
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        var answers = new List<string>();
        foreach (var (name, password, code) in new[] { ("nobody", Password, CurrentCode()), (Name, "Wrong-horse-1", CurrentCode()), (Name, Password, "000000x") })
        {
            using var response = await SignInAsync(client, ip, name, password, code);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            answers.Add(Alert(await response.Content.ReadAsStringAsync(Ct)));
        }

        Assert.Single(answers.Distinct());
        Assert.NotEmpty(answers[0]);
        var audit = await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.Where(a => a.Action.StartsWith("signin.")).OrderBy(a => a.Id).Select(a => new { a.Action, a.UserId }).ToListAsync(Ct));
        Assert.Equal([("signin.failed", null), ("signin.failed", user.Id), (LocalAccount.WrongCodeAction, user.Id), ("signin.failed", user.Id)], audit.Select(a => (a.Action, a.UserId)));

        // A recovery code works, once.
        using var first = await SignInAsync(client, ip, Name, Password, recovery[0]);
        using var second = await SignInAsync(client, ip, Name, Password, recovery[0]);
        Assert.Equal((HttpStatusCode.Redirect, HttpStatusCode.OK), (first.StatusCode, second.StatusCode));
    }

    [Fact]
    public async Task A_code_used_already_is_called_that_but_still_noted()
    {
        await CreateAsync();
        using var client = _fixture.Factory.AnonymousClient();
        var (ip, code) = (SigninFixture.NewIp(), CurrentCode());

        using var first = await SignInAsync(client, ip, Name, Password, code);
        using var second = await SignInAsync(_fixture.Factory.AnonymousClient(), ip, Name, Password, code);

        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Contains("used already", Alert(await second.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Equal(1, await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.CountAsync(a => a.Action == LocalAccount.WrongCodeAction, Ct)));
    }

    [Fact]
    public async Task An_admin_who_confirms_gives_it_new_recovery_codes()
    {
        var (user, old) = await CreateAsync();
        var root = await _fixture.AddUserAsync("root", null, GroupLevels.Admin);
        var helper = await _fixture.AddUserAsync("helper", null, GroupLevels.CoAdmin);
        var secret = Totp.NewSecret();
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(root.Id), secret, Ct);
            return true;
        });

        Assert.NotNull((await RenewAsync(root, null)).Error);
        // Neither the Local account's own code nor one of its recovery codes is the Admin's.
        Assert.NotNull((await RenewAsync(root, CurrentCode())).Error);
        Assert.NotNull((await RenewAsync(root, old[0])).Error);
        Assert.NotNull((await RenewAsync(helper, null)).Error);
        Assert.Equal(user.TotpRecoveryCodes, (await LocalAsync()).TotpRecoveryCodes);

        var (codes, error) = await RenewAsync(root, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)));
        Assert.Null(error);
        Assert.Equal(10, codes!.Count);
        Assert.True(await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.Action == RecoveryCodes.RenewedAction && a.UserId == root.Id, Ct)));

        using var before = await SignInAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), Name, Password, old[0]);
        using var after = await SignInAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), Name, Password, codes[0]);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Redirect), (before.StatusCode, after.StatusCode));

        // Its page, for Admins, says how many are left.
        using var admin = await _fixture.Factory.SignedInClientAsync(root);
        Assert.Contains("9 recovery codes left.", await admin.GetStringAsync(new Uri(LocalAccountPage.Path, UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lockout_of_the_normal_sign_in_doesnt_close_its_door()
    {
        var (user, _) = await CreateAsync();
        var ip = SigninFixture.NewIp();
        var throttle = _fixture.Factory.Services.GetRequiredService<SignInThrottle>();
        for (var i = 0; i < 200; i++)
        {
            throttle.RecordFailure(ip, SignInThrottle.AccountKey(user.Id), new SigninSettings());
        }

        Assert.True(throttle.IsLockedOut(ip, SignInThrottle.AccountKey(user.Id)));
        using var client = _fixture.Factory.AnonymousClient();
        using var response = await SignInAsync(client, ip, Name, Password, CurrentCode());

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task Without_its_two_factor_secret_it_never_signs_in_with_the_password_alone()
    {
        var (user, _) = await CreateAsync();
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().RemoveAsync(PasswordSignIn.TotpSecretName(user.Id), Ct);
            return true;
        });
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await SignInAsync(client, SigninFixture.NewIp(), Name, Password, CurrentCode());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await CountsAsync(user.Id, sessions: 0, links: 0);
    }

    [Fact]
    public async Task Nobody_can_disable_demote_or_link_it_or_turn_off_its_second_step()
    {
        var (user, _) = await CreateAsync();
        var root = await _fixture.AddUserAsync("root", null, GroupLevels.Admin);
        var caller = new CurrentUser(root.Id, root.Username, GroupLevels.Admin, null);
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings { Mode = "both", Enabled = true, Hosts = ["ldap://dc.example.test"], BaseDn = "dc=example,dc=test" });

        await _fixture.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            var target = await db.Users.SingleAsync(u => u.Id == user.Id, Ct);
            Assert.NotNull(await UserRules.CheckDisableAsync(db, caller, target, Ct));
            Assert.NotNull(await UserRules.CheckGroupChangeAsync(db, caller, target, GroupLevels.User, Ct));
            Assert.NotNull(await UserSignIns.ResetTwoFactorAsync(services, caller, user.Id, Ct));
            Assert.False(await TwoFactorReset.ResetAsync(db, services.GetRequiredService<SecretStore>(), TimeProvider.System, user.Id, caller, Ct));
            Assert.Equal(LocalAccount.NoOtherSignIn, (await UserSignIns.LinkDirectoryAsync(services, caller, user.Id, Ct))?.Message);
            Assert.Equal(LocalAccount.NoOtherSignIn, await OidcAccounts.LinkProblemAsync(
                db, OidcPresets.Ship, "SHIP", new OidcIdentity("https://ship.example.com", "someone", "someone", null, null, []), user.Id, Ct));
            UserRules.NoteIdentifierChange(caller, target);
            Assert.False(target.IdentifiersTrusted);
            // Its password, name and end are only on its own page, which asks who's there and raises an alert.
            Assert.Equal(LocalAccount.OnItsPage, await UserRules.CheckDeleteAsync(db, caller, target, Ct));
            Assert.Equal(LocalAccount.OnItsPage, await UserFormSave.DeleteAsync(db, caller, user.Id, TimeProvider.System, Ct));
            Assert.Equal(LocalAccount.OnItsPage, await UserFormSave.SetPasswordAsync(db, caller, user.Id, "Another-horse-2", TimeProvider.System, Ct));
            Assert.Equal(LocalAccount.OnItsPage, await UserRules.CheckUsernameAsync(db, "hidden", user.Id, Ct));
            Assert.Null(await UserRules.CheckUsernameAsync(db, Name, user.Id, Ct));
            return true;
        });
        await CountsAsync(user.Id, sessions: 0, links: 0);
        Assert.False((await _fixture.ReloadAsync(user.Id)).Disabled);
    }

    [Fact]
    public async Task Only_its_own_session_may_check_its_password_elsewhere()
    {
        var (user, _) = await CreateAsync();

        await _fixture.WithScopeAsync(async services =>
        {
            var signIn = services.GetRequiredService<PasswordSignIn>();
            var http = new DefaultHttpContext { RequestServices = services };
            var settings = new SigninSettings();
            Assert.Equal(SignInStatus.Success, (await signIn.CheckPasswordAsync(http, settings, Name, Password, Ct, signedInAs: user.Id)).Status);
            Assert.Equal(SignInStatus.Failed, (await signIn.CheckPasswordAsync(http, settings, Name, Password, Ct, signedInAs: user.Id + 1)).Status);
            return true;
        });
    }

    [Fact]
    public async Task An_admin_makes_it_only_with_a_working_code_and_there_is_only_one()
    {
        var root = await _fixture.AddUserAsync("root", null, GroupLevels.Admin);
        var helper = await _fixture.AddUserAsync("helper", null, GroupLevels.CoAdmin);

        Assert.NotNull((await SaveAsync(helper, Name, Password, CurrentCode())).Error);
        Assert.NotNull((await SaveAsync(root, Name, Password, "000000x")).Error);
        Assert.NotNull((await SaveAsync(root, Name, "short", CurrentCode())).Error);
        Assert.NotNull((await SaveAsync(root, "root", Password, CurrentCode())).Error);
        Assert.False(await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.AnyAsync(u => u.IsLocalAccount, Ct)));

        var code = CurrentCode();
        var (codes, error) = await SaveAsync(root, Name, Password, code);
        Assert.Null(error);
        Assert.NotEmpty(codes!);
        var made = await LocalAsync();
        Assert.Equal((GroupLevels.Admin, true, false), (made.GroupId, made.DirectorySignInDisabled, made.IdentifiersTrusted));

        // The code that proved the authenticator can't sign in as well.
        using var client = _fixture.Factory.AnonymousClient();
        using var reused = await SignInAsync(client, SigninFixture.NewIp(), Name, Password, code);
        Assert.Equal(HttpStatusCode.OK, reused.StatusCode);

        Assert.Equal(StatusCodes.Status409Conflict, (await SaveAsync(root, "second", Password, CurrentCode())).Error?.Status);
    }

    [Fact]
    public async Task Setting_it_up_again_ends_the_old_password_codes_and_sessions()
    {
        var (user, recovery) = await CreateAsync();
        using var client = _fixture.Factory.AnonymousClient();
        using var before = await SignInAsync(client, SigninFixture.NewIp(), Name, Password, recovery[0]);
        Assert.Equal(HttpStatusCode.Redirect, before.StatusCode);

        var (codes, error) = await CreateAgainAsync("Another-horse-2");

        Assert.Null(error);
        Assert.Equal(user.Id, (await LocalAsync()).Id);
        using var old = await client.GetAsync(new Uri("/admin", UriKind.Relative), Ct);
        Assert.NotEqual(HttpStatusCode.OK, old.StatusCode);
        using var fresh = _fixture.Factory.AnonymousClient();
        using var oldWay = await SignInAsync(fresh, SigninFixture.NewIp(), Name, Password, recovery[1]);
        using var oldCode = await SignInAsync(fresh, SigninFixture.NewIp(), Name, "Another-horse-2", recovery[1]);
        using var newWay = await SignInAsync(fresh, SigninFixture.NewIp(), Name, "Another-horse-2", codes![0]);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Redirect), (oldWay.StatusCode, oldCode.StatusCode, newWay.StatusCode));
    }

    [Fact]
    public void Addresses_get_ten_tries_and_the_account_itself_only_gets_slower()
    {
        var clock = new Clock();
        var limits = new LocalSignInLimits(clock);
        for (var i = 0; i < LocalSignInLimits.TriesPerAddress; i++)
        {
            Assert.NotNull(limits.Start("2001:db8:1:2::1"));
            limits.Failed();
        }

        // The whole IPv6 network counts as one, and nobody else is shut out: they wait a few seconds at most.
        Assert.Null(limits.Start("2001:db8:1:2::ffff"));
        Assert.Equal(LocalSignInLimits.LongestDelay, limits.Start("192.0.2.7"));
        limits.Succeeded("192.0.2.7");
        Assert.Equal(TimeSpan.Zero, limits.Start("192.0.2.7"));

        clock.Now += LocalSignInLimits.Window;
        Assert.Equal(TimeSpan.Zero, limits.Start("2001:db8:1:2::1"));
    }

    [Fact]
    public void Codes_after_the_right_password_are_limited_for_everyone_together()
    {
        var clock = new Clock();
        var limits = new LocalSignInLimits(clock);
        Assert.All(Enumerable.Range(0, LocalSignInLimits.WrongCodes), _ => Assert.True(limits.TryCode("one")));
        Assert.False(limits.TryCode("one"));
        // Set up again.
        Assert.True(limits.TryCode("two"));
        Assert.All(Enumerable.Range(1, LocalSignInLimits.WrongCodes - 1), _ => Assert.True(limits.TryCode("two")));
        Assert.False(limits.TryCode("two"));

        clock.Now += LocalSignInLimits.Window;
        Assert.True(limits.TryCode("two"));
    }

    [Fact]
    public async Task Set_up_again_it_works_at_once_after_somebody_used_up_the_codes()
    {
        await CreateAsync();
        using var client = _fixture.Factory.AnonymousClient();
        for (var i = 0; i < LocalSignInLimits.WrongCodes; i++)
        {
            using var wrong = await SignInAsync(client, SigninFixture.NewIp(), Name, Password, "000000x");
        }

        var (codes, _) = await CreateAgainAsync("Another-horse-2");
        using var response = await SignInAsync(client, SigninFixture.NewIp(), Name, "Another-horse-2", codes![0]);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task Only_an_admin_who_confirms_deletes_it_and_other_routes_refuse()
    {
        var (user, _) = await CreateAsync();
        var root = await _fixture.AddUserAsync("root", null, GroupLevels.Admin);
        var helper = await _fixture.AddUserAsync("helper", null, GroupLevels.CoAdmin);
        using var api = await _fixture.Factory.SignedInClientAsync(root);
        var path = $"/api/v2/users/{user.Id}";
        (await CompatCalls.DeleteAsync(api, path)).AssertError(HttpStatusCode.Conflict, LocalAccount.OnItsPage.Message);
        (await CompatCalls.PutAsync(api, path, new { password = "Another-horse-2" })).AssertError(HttpStatusCode.Conflict, LocalAccount.OnItsPage.Message);

        // This Admin has a second factor, so it's asked for.
        var secret = Totp.NewSecret();
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(root.Id), secret, Ct);
            return true;
        });
        Assert.NotNull(await DeleteAsync(root));
        Assert.NotNull(await DeleteAsync(root, "000000"));
        Assert.NotNull(await DeleteAsync(helper));
        Assert.Equal(user.Id, (await LocalAsync()).Id);

        Assert.Null(await DeleteAsync(root, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow))));
        Assert.False(await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.AnyAsync(u => u.IsLocalAccount, Ct)));
        Assert.True(await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.Action == LocalAccount.DeletedAction, Ct)));
    }

    [Fact]
    public async Task The_admin_pages_show_it_to_admins()
    {
        await CreateAsync();
        var root = await _fixture.AddUserAsync("root", null, GroupLevels.Admin);
        var helper = await _fixture.AddUserAsync("helper", null, GroupLevels.CoAdmin);
        using var admin = await _fixture.Factory.SignedInClientAsync(root);
        using var coAdmin = await _fixture.Factory.SignedInClientAsync(helper);
        var path = new Uri(LocalAccountPage.Path, UriKind.Relative);

        Assert.Contains(LocalAccount.SignInPath, await admin.GetStringAsync(path, Ct), StringComparison.Ordinal);
        using var refused = await coAdmin.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    private string CurrentCode() => Totp.Code(_secret, Totp.StepAt(DateTimeOffset.UtcNow));

    private static string Alert(string html)
    {
        var start = html.IndexOf("role=\"alert\"", StringComparison.Ordinal);
        return start < 0 ? string.Empty : html[start..html.IndexOf("</p>", start, StringComparison.Ordinal)];
    }

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string ip, string name, string password, string code)
    {
        var html = await client.GetStringAsync(Page, Ct);
        return await SigninFixture.PostFormAsync(client, ip, Page, html, "signin-local", ("Username", name), ("Password", password), ("Code", code));
    }

    private async Task<(User User, IReadOnlyList<string> Recovery)> CreateAsync()
    {
        var (codes, error) = await CreateAgainAsync(Password);
        Assert.Null(error);
        return (await LocalAsync(), codes!);
    }

    private Task<User> LocalAsync() => _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Ct));

    // As the command line does it: no code needed yet.
    private Task<(IReadOnlyList<string>? Codes, AdminError? Error)> CreateAgainAsync(string password) =>
        RunAsync(services => LocalAccount.SaveAsync(AdminCall.ForCommandLine(services), Name, password, _secret, null, null, Ct));

    private Task<(IReadOnlyList<string>? Codes, AdminError? Error)> SaveAsync(User caller, string name, string password, string code) =>
        RunAsync(services => LocalAccount.SaveAsync(Confirmed.Page(services, caller), name, password, _secret, code, null, Ct));

    private Task<(IReadOnlyList<string>? Codes, AdminError? Error)> RunAsync(Func<IServiceProvider, Task<(IReadOnlyList<string>?, AdminError?)>> save) =>
        _fixture.WithScopeAsync(async services =>
        {
            (IReadOnlyList<string>? Codes, AdminError? Error) result = default;
            await AdminWrite.RunAsync(services.GetRequiredService<HomePortDb>(), async () => (result = await save(services)).Error, Ct);
            return result;
        });

    private Task<(IReadOnlyList<string>? Codes, AdminError? Error)> RenewAsync(User caller, string? code) =>
        RunAsync(services => LocalAccount.RenewCodesAsync(AdminCall.ForPage(services, new CurrentUser(caller.Id, caller.Username, caller.GroupId, "page")), code, Ct));

    private Task<AdminError?> DeleteAsync(User caller, string? code = null) =>
        _fixture.WithScopeAsync(services => AdminWrite.RunAsync(services.GetRequiredService<HomePortDb>(),
            () => LocalAccount.DeleteAsync(AdminCall.ForPage(services, new CurrentUser(caller.Id, caller.Username, caller.GroupId, "page")), code, Ct), Ct));

    private Task<bool> CountsAsync(int userId, int sessions, int links) =>
        _fixture.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            Assert.Equal((sessions, links), (await db.Sessions.CountAsync(s => s.UserId == userId, Ct), await db.ExternalLogins.CountAsync(l => l.UserId == userId, Ct)));
            return true;
        });

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(60);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
