using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using HomePort.Data;
using HomePort.Integrations.Plex;
using HomePort.Integrations.PlexTv;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.SelfService;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The Organizr-compatible account routes: 2FA set-up and removal, the lock screen, registration and Plex servers.</summary>
public sealed class AccountCompatTests(AccountCompatTests.Fixture fixture) : IClassFixture<AccountCompatTests.Fixture>
{
    private const string Password = "Correct-horse-battery-1";
    private const string PlexToken = "synthetic-plex-token-0123";

    public sealed class Fixture : IDisposable
    {
        internal FakePlexResources PlexTv { get; } = new();

        internal FakeLdapGateway Ldap { get; } = new();

        internal ShiftedClock Clock { get; } = new();

        internal SessionReadHook SessionReads { get; } = new();

        public HomePortFactory Factory { get; }

        public Fixture() => Factory = new HomePortFactory
        {
            ConfigureServices = services =>
            {
                services.AddHttpClient<PlexTvClient>().ConfigurePrimaryHttpMessageHandler(() => PlexTv);
                services.AddSingleton<LdapGateway>(Ldap);
                services.AddSingleton<TimeProvider>(Clock);
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(SessionReads));
            },
        };

        public void Dispose() => Factory.Dispose();
    }

    /// <summary>
    /// Runs a test's action once, right after the first query reading the lock flag of the armed session has its row
    /// (and before anything else in that request reads the session again).
    /// </summary>
    internal sealed class SessionReadHook : DbCommandInterceptor
    {
        private Armed? _armed;

        /// <summary>Arms the hook; the task completes once <paramref name="action"/> ran.</summary>
        public Task Arm(string sessionId, Func<Task> action)
        {
            var armed = new Armed(sessionId, action, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref _armed, armed);
            return armed.Done.Task;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) is { } armed && command.CommandText.Contains("ScreenLocked", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, armed.SessionId)) &&
                Interlocked.CompareExchange(ref _armed, null, armed) == armed)
            {
                await armed.Action();
                armed.Done.SetResult();
            }

            return result;
        }

        private sealed record Armed(string SessionId, Func<Task> Action, TaskCompletionSource Done);
    }

    /// <summary>The real time, moved by <see cref="Offset"/> (tests that move it put it back).</summary>
    internal sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        /// <summary>When set, the time stands still here.</summary>
        public DateTimeOffset? FrozenAt { get; set; }

        public override DateTimeOffset GetUtcNow() => FrozenAt ?? base.GetUtcNow() + Offset;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    // ---- 2FA ----

    [Fact]
    public async Task Two_factor_set_up_needs_a_checked_code_and_never_returns_a_stored_secret()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa"));
        using var client = await Factory.SignedInClientAsync(user);

        (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/sms")).AssertError(HttpStatusCode.UnprocessableEntity, "Only google (TOTP) 2FA is supported");
        var created = await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password });
        created.AssertSuccess(null);
        var secret = created.Data.GetProperty("secret").GetString()!;
        Assert.True(Totp.IsUsableSecret(secret));
        Assert.StartsWith("data:image/png;base64,", created.Data.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.StartsWith($"otpauth://totp/HomePort:{user.Username}?secret={secret}&", created.Data.GetProperty("uri").GetString(), StringComparison.Ordinal);

        // Saving before any code was checked, a secret HomePort didn't make, and a wrong code are all refused.
        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, type = "google" })).AssertError(HttpStatusCode.UnprocessableEntity, "Verify a code from the app first");
        var other = Totp.NewSecret();
        (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret = other, code = CodeNow(other), type = "google" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "No 2FA set-up for this secret, or it expired. Start again.");
        (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = WrongCode(secret), type = "google" })).AssertError(HttpStatusCode.UnprocessableEntity, "Wrong 2FA");
        Assert.False(await HasTwoFactorAsync(user.Id));

        (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = CodeNow(secret), type = "google" })).AssertSuccess("2FA code verified");
        var saved = await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, type = "google" });
        saved.AssertSuccess("2FA enabled");
        Assert.Equal(10, saved.Data.GetProperty("recoveryCodes").GetArrayLength());

        Assert.Equal(secret, await SecretAsync(PasswordSignIn.TotpSecretName(user.Id)));
        Assert.Null(await SecretAsync(TwoFactorCompatEndpoints.PendingSecretName(user.Id)));
        var stored = await Factory.QueryAsync(db => db.Users.SingleAsync(u => u.Id == user.Id, Ct));
        Assert.NotNull(stored.TotpLastStep);
        Assert.NotEqual(user.SecurityStamp, stored.SecurityStamp);
        Assert.Contains(await Factory.AuditAsync("user.2fa.on"), a => a.UserId == user.Id);

        // Once it's on, a new set-up is refused rather than handing out anything.
        var again = await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password });
        again.AssertError(HttpStatusCode.Conflict, "2FA is already enabled");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, again.Data.ValueKind);
        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, code = CodeNow(secret) })).AssertError(HttpStatusCode.Conflict, "2FA is already enabled");

        // Sign-in now asks for the code.
        using var anonymous = Factory.AnonymousClient();
        using var login = await SigninFixture.CompatLoginAsync(anonymous, SigninFixture.NewIp(), ("username", user.Username), ("password", Password));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, login.StatusCode);
    }

    [Fact]
    public async Task The_newest_checked_step_is_kept_so_no_checked_code_works_again_at_sign_in()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-step"));
        using var client = await Factory.SignedInClientAsync(user);
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;

        // The server's clock stands still mid-step, so "the previous step" stays inside the window whatever the real time does.
        var frozen = DateTimeOffset.FromUnixTimeSeconds((Totp.StepAt(DateTimeOffset.UtcNow) * Totp.StepSeconds) + 10);
        var step = Totp.StepAt(frozen);
        fixture.Clock.FrozenAt = frozen;
        try
        {
            // The current code, then the previous one (still inside the window), then save.
            (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = Totp.Code(secret, step) })).AssertSuccess("2FA code verified");
            (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = Totp.Code(secret, step - 1) })).AssertSuccess("2FA code verified");
            (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret })).AssertSuccess("2FA enabled");
        }
        finally
        {
            fixture.Clock.FrozenAt = null;
        }

        Assert.Equal(step, await Factory.QueryAsync(db => db.Users.Where(u => u.Id == user.Id).Select(u => u.TotpLastStep).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_new_set_up_racing_a_save_never_leaves_both_done()
    {
        for (var round = 0; round < 8; round++)
        {
            var user = await AddUserAsync(CompatCalls.Unique("tfa-race"));
            using var client = await Factory.SignedInClientAsync(user);
            var first = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;
            (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret = first, code = CodeNow(first) })).AssertSuccess("2FA code verified");

            var save = SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret = first });
            var replace = SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password });
            var (saved, replaced) = (await save, await replace);

            // Either the save won (and the new set-up was refused), or the new set-up won (and the save found it replaced).
            Assert.NotEqual(saved.Status == HttpStatusCode.OK, replaced.Status == HttpStatusCode.OK);
            var pending = await SecretAsync(TwoFactorCompatEndpoints.PendingSecretName(user.Id));
            if (replaced.Status == HttpStatusCode.OK)
            {
                Assert.False(await HasTwoFactorAsync(user.Id));
                Assert.Contains(replaced.Data.GetProperty("secret").GetString()!, pending, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(first, await SecretAsync(PasswordSignIn.TotpSecretName(user.Id)));
                Assert.Null(pending);
            }
        }
    }

    [Fact]
    public async Task Checking_a_code_for_a_replaced_set_up_never_writes_it_back()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-replaced"));
        using var client = await Factory.SignedInClientAsync(user);
        var first = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;
        var second = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;

        (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret = first, code = CodeNow(first) }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "No 2FA set-up for this secret, or it expired. Start again.");

        Assert.Contains(second, await SecretAsync(TwoFactorCompatEndpoints.PendingSecretName(user.Id)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saving_with_a_code_works_without_a_separate_check()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-put"));
        using var client = await Factory.SignedInClientAsync(user);
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;

        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret = secret.ToLowerInvariant(), code = CodeNow(secret) })).AssertSuccess("2FA enabled");

        Assert.True(await HasTwoFactorAsync(user.Id));
    }

    [Fact]
    public async Task Set_up_codes_are_limited_per_account()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-brute"));
        using var client = await Factory.SignedInClientAsync(user);
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;

        for (var i = 0; i < TwoFactorCompatEndpoints.CodesPerWindow; i++)
        {
            (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = WrongCode(secret) })).AssertError(HttpStatusCode.UnprocessableEntity, "Wrong 2FA");
        }

        (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = CodeNow(secret) })).AssertError(HttpStatusCode.TooManyRequests, "Too many requests. Try again later.");
        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, code = CodeNow(secret) })).AssertError(HttpStatusCode.TooManyRequests, "Too many requests. Try again later.");
        Assert.False(await HasTwoFactorAsync(user.Id));
    }

    [Fact]
    public async Task The_local_account_cant_remove_its_own_two_factor()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-local"));
        await Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsLocalAccount, true)));
        using var client = await Factory.SignedInClientAsync(user);
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;
        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, code = CodeNow(secret) })).AssertSuccess("2FA enabled");

        (await SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = CodeNow(secret) })).AssertError(HttpStatusCode.Conflict, HomePort.Web.Auth.LocalAccount.KeepsTwoFactor);

        Assert.True(await HasTwoFactorAsync(user.Id));
    }

    [Fact]
    public async Task Removing_two_factor_needs_a_current_or_recovery_code_and_counts_towards_the_lockout()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-off"));
        using var client = await Factory.SignedInClientAsync(user);
        (await SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = "123456" })).AssertError(HttpStatusCode.Conflict, "2FA is not enabled");
        var (secret, recoveryCodes) = await EnableAsync(client);
        var ip = SigninFixture.NewIp();

        (await SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", ip: ip)).AssertError(HttpStatusCode.UnprocessableEntity, "code was not supplied");
        (await SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = WrongCode(secret) }, ip)).AssertError(HttpStatusCode.UnprocessableEntity, "Wrong 2FA");
        Assert.True(await HasTwoFactorAsync(user.Id));

        (await SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = recoveryCodes[0] }, ip)).AssertSuccess("2FA removed");
        Assert.False(await HasTwoFactorAsync(user.Id));
        Assert.Contains(await Factory.AuditAsync("user.2fa.off"), a => a.UserId == user.Id);

        // Guessing locks the account out like guessing at sign-in; then even the right code is refused.
        var guesser = await AddUserAsync(CompatCalls.Unique("tfa-guess"));
        using var guesserClient = await Factory.SignedInClientAsync(guesser);
        var (guesserSecret, _) = await EnableAsync(guesserClient);
        var guesserIp = SigninFixture.NewIp();
        CompatResult last;
        var attempts = 0;
        do
        {
            last = await SendAsync(guesserClient, HttpMethod.Delete, "/api/v2/2fa", new { code = WrongCode(guesserSecret) }, guesserIp);
            attempts++;
        }
        while (last.Status == HttpStatusCode.UnprocessableEntity && attempts < 20);

        last.AssertError(HttpStatusCode.Forbidden, "User is locked out");
        (await SendAsync(guesserClient, HttpMethod.Delete, "/api/v2/2fa", new { code = CodeNow(guesserSecret) }, guesserIp)).AssertError(HttpStatusCode.Forbidden, "User is locked out");
        Assert.True(await HasTwoFactorAsync(guesser.Id));
    }

    [Fact]
    public async Task Two_removals_racing_with_different_recovery_codes_remove_once()
    {
        for (var round = 0; round < 5; round++)
        {
            var user = await AddUserAsync(CompatCalls.Unique("tfa-race-off"));
            using var client = await Factory.SignedInClientAsync(user);
            var (_, recoveryCodes) = await EnableAsync(client);

            var results = await Task.WhenAll(
                SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = recoveryCodes[0] }),
                SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = recoveryCodes[1] }));

            Assert.Single(results, r => r.Status == HttpStatusCode.OK);
            Assert.Single(results, r => r.Status == HttpStatusCode.Conflict && r.Message == "2FA is not enabled");
            Assert.Single(await Factory.AuditAsync("user.2fa.off"), a => a.UserId == user.Id);
        }
    }

    [Fact]
    public async Task A_wrong_removal_code_is_audited_and_a_new_secret_survives_an_old_code()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-old-code"));
        using var client = await Factory.SignedInClientAsync(user);
        var (firstSecret, firstCodes) = await EnableAsync(client);
        (await SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = firstCodes[0] })).AssertSuccess("2FA removed");
        var (secondSecret, _) = await EnableAsync(client);

        (await SendAsync(client, HttpMethod.Delete, "/api/v2/2fa", new { code = firstCodes[1] })).AssertError(HttpStatusCode.UnprocessableEntity, "Wrong 2FA");

        Assert.Equal(secondSecret, await SecretAsync(PasswordSignIn.TotpSecretName(user.Id)));
        Assert.NotEqual(firstSecret, secondSecret);
        Assert.Contains(await Factory.AuditAsync("signin.failed"), a => a.UserId == user.Id);
    }

    [Fact]
    public async Task Two_factor_routes_need_a_signed_in_account()
    {
        using var guest = Factory.AnonymousClient();
        (await SendAsync(guest, HttpMethod.Post, "/api/v2/2fa/google")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await SendAsync(guest, HttpMethod.Post, "/api/v2/2fa", new { secret = "ABC", code = "123456" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await SendAsync(guest, HttpMethod.Put, "/api/v2/2fa", new { secret = "ABC" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await SendAsync(guest, HttpMethod.Delete, "/api/v2/2fa", new { code = "123456" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    // ---- Lock screen ----

    [Fact]
    public async Task A_locked_session_is_refused_everywhere_until_the_password_unlocks_it()
    {
        var user = await AddUserAsync(CompatCalls.Unique("locker"), GroupLevels.CoAdmin);
        using var client = Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        (string Name, string Value) compatCookie;
        using (var login = await SigninFixture.CompatLoginAsync(client, ip, ("username", user.Username), ("password", Password)))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            compatCookie = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix)!.Value;
        }

        (await SendAsync(client, HttpMethod.Get, "/api/v2/users")).AssertSuccess(null);

        // Forward auth keeps allowed sessions for a few seconds: warm that for both cookies (the browser's, and a proxy
        // forwarding only the compat cookie), so the checks after the lock prove the lock drops what was kept.
        Assert.Equal(HttpStatusCode.OK, await GateAsync(client, null));
        Assert.Equal(HttpStatusCode.OK, await GateAsync(null, compatCookie));
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock", ip: ip)).AssertSuccess("User locked");
        Assert.Equal(HttpStatusCode.Unauthorized, await GateAsync(client, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await GateAsync(null, compatCookie));
        Assert.True(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && s.ScreenLocked, Ct)));

        // The API, forward auth and the portal all treat the browser as signed out, but its session cookie stays.
        (await SendAsync(client, HttpMethod.Get, "/api/v2/users")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        using (var me = await client.GetAsync(new Uri("/api/v2/token/me", UriKind.Relative), Ct))
        {
            Assert.Contains("\"loggedin\":false", await me.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.DoesNotContain(SigninFixture.SetCookies(me), c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal) || c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal));
        }

        using (var page = await client.GetAsync(new Uri("/account", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
            Assert.Equal(AuthSetup.SignInPath, new Uri(new Uri("http://localhost"), page.Headers.Location!).AbsolutePath);
        }

        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock", ip: ip)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { }, ip)).AssertError(HttpStatusCode.UnprocessableEntity, "Password was not supplied");
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = "not-the-password" }, ip)).AssertError(HttpStatusCode.Unauthorized, "User credentials incorrect");
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = Password }, ip)).AssertSuccess("User unlocked");

        (await SendAsync(client, HttpMethod.Get, "/api/v2/users")).AssertSuccess(null);
        Assert.Equal(HttpStatusCode.OK, await GateAsync(client, null));
        Assert.Equal(HttpStatusCode.OK, await GateAsync(null, compatCookie));

        Assert.Contains(await Factory.AuditAsync(LockCompatEndpoints.LockAction), a => a.UserId == user.Id);
        Assert.Contains(await Factory.AuditAsync(LockCompatEndpoints.UnlockAction), a => a.UserId == user.Id);
    }

    [Fact]
    public async Task Unlocking_is_rate_limited_like_sign_in()
    {
        var user = await AddUserAsync(CompatCalls.Unique("unlock-guess"));
        using var client = await Factory.SignedInClientAsync(user);
        var ip = SigninFixture.NewIp();
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock", ip: ip)).AssertSuccess("User locked");

        CompatResult last;
        var attempts = 0;
        do
        {
            last = await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = "wrong-" + attempts }, ip);
            attempts++;
        }
        while (last.Status == HttpStatusCode.Unauthorized && attempts < 20);

        last.AssertError(HttpStatusCode.Forbidden, "User is locked out");
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = Password }, ip)).AssertError(HttpStatusCode.Forbidden, "User is locked out");
        Assert.True(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && s.ScreenLocked, Ct)));
    }

    [Fact]
    public async Task Unlock_without_a_locked_session()
    {
        using var guest = Factory.AnonymousClient();
        (await SendAsync(guest, HttpMethod.Post, "/api/v2/users/unlock", new { password = Password })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await SendAsync(guest, HttpMethod.Post, "/api/v2/users/lock")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");

        var user = await AddUserAsync(CompatCalls.Unique("not-locked"));
        using var client = await Factory.SignedInClientAsync(user);
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = "anything" })).AssertSuccess("User was not locked");
    }

    [Fact]
    public async Task Signing_in_or_out_from_behind_the_lock_screen_ends_the_locked_session()
    {
        var user = await AddUserAsync(CompatCalls.Unique("relogin"));
        using var client = await Factory.SignedInClientAsync(user);
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock")).AssertSuccess("User locked");
        var locked = await Factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct));

        using (var login = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", user.Username), ("password", Password)))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        Assert.True(await Factory.QueryAsync(db => db.Sessions.Where(s => s.Id == locked.Id).Select(s => s.Revoked).SingleAsync(Ct)));
        Assert.True((await SendAsync(client, HttpMethod.Get, "/api/v2/token/me")).Data.GetProperty("loggedin").GetBoolean());

        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock")).AssertSuccess("User locked");
        using (var logout = await client.GetAsync(new Uri("/api/v2/logout", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        }

        Assert.False(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && !s.Revoked, Ct)));
    }

    [Fact]
    public async Task Unlocking_sets_the_app_sso_cookies_again_that_the_lock_cleared()
    {
        var user = await AddUserAsync(CompatCalls.Unique("sso-unlock"));
        await SetSecretAsync(HomePort.Web.Sso.Plex.PlexSsoSettings.TokenSecretName(user.Id), PlexToken);
        await SaveSectionAsync(HomePort.Web.Sso.Plex.PlexSsoSettings.Section, new HomePort.Web.Sso.Plex.PlexSsoSettings { Enabled = true });
        try
        {
            using var client = Factory.AnonymousClient();
            var ip = SigninFixture.NewIp();
            using (var login = await SigninFixture.CompatLoginAsync(client, ip, ("username", user.Username), ("password", Password)))
            {
                Assert.Equal(PlexToken, SigninFixture.FindCookie(login, "mpt")?.Value);
            }

            (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock", ip: ip)).AssertSuccess("User locked");

            // The lock deleted the Plex token cookie (see Locking_deletes_the_app_sso_cookies_but_keeps_the_session_cookies).
            using (var me = await client.GetAsync(new Uri("/api/v2/token/me", UriKind.Relative), Ct))
            {
                Assert.Contains("\"loggedin\":false", await me.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            using var unlock = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/users/unlock", UriKind.Relative)) { Content = JsonContent.Create(new { password = Password }) };
            unlock.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
            using var unlocked = await client.SendAsync(unlock, Ct);

            Assert.Equal(HttpStatusCode.OK, unlocked.StatusCode);
            Assert.Equal(PlexToken, SigninFixture.FindCookie(unlocked, "mpt")?.Value);
            Assert.NotNull(SigninFixture.FindCookie(unlocked, CompatKeys.CookiePrefix));
        }
        finally
        {
            await SaveSectionAsync(HomePort.Web.Sso.Plex.PlexSsoSettings.Section, new HomePort.Web.Sso.Plex.PlexSsoSettings());
        }
    }

    [Fact]
    public async Task Locking_deletes_the_app_sso_cookies_but_keeps_the_session_cookies()
    {
        var user = await AddUserAsync(CompatCalls.Unique("sso-lock"));
        await SetSecretAsync(HomePort.Web.Sso.Plex.PlexSsoSettings.TokenSecretName(user.Id), PlexToken);
        await SaveSectionAsync(HomePort.Web.Sso.Plex.PlexSsoSettings.Section, new HomePort.Web.Sso.Plex.PlexSsoSettings { Enabled = true });
        try
        {
            using var client = Factory.AnonymousClient();
            var ip = SigninFixture.NewIp();
            using (var login = await SigninFixture.CompatLoginAsync(client, ip, ("username", user.Username), ("password", Password)))
            {
                Assert.Equal(PlexToken, SigninFixture.FindCookie(login, "mpt")?.Value);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/users/lock", UriKind.Relative));
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
            using var locked = await client.SendAsync(request, Ct);

            Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
            var cookies = SigninFixture.SetCookies(locked).ToList();
            Assert.Contains(cookies, c => c.StartsWith("mpt=;", StringComparison.Ordinal));
            Assert.DoesNotContain(cookies, c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal) || c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal));
            (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = Password }, ip)).AssertSuccess("User unlocked");
        }
        finally
        {
            await SaveSectionAsync(HomePort.Web.Sso.Plex.PlexSsoSettings.Section, new HomePort.Web.Sso.Plex.PlexSsoSettings());
        }
    }

    [Fact]
    public async Task A_copied_compat_token_unlocks_only_from_the_browser_it_was_issued_to()
    {
        var user = await AddUserAsync(CompatCalls.Unique("copied"));
        await SaveSectionAsync(SigninSettings.Section, new SigninSettings { MatchUserAgent = true });
        try
        {
            using var client = Factory.AnonymousClient();
            var ip = SigninFixture.NewIp();
            (string Name, string Value) token;
            using (var login = await SigninFixture.CompatLoginAsync(client, ip, ("username", user.Username), ("password", Password)))
            {
                token = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix)!.Value;
            }

            (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock", ip: ip)).AssertSuccess("User locked");

            async Task<CompatResult> UnlockWithTokenAsync(string? userAgent)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/users/unlock", UriKind.Relative)) { Content = JsonContent.Create(new { password = Password }) };
                request.Headers.Add("Cookie", $"{token.Name}={token.Value}");
                request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
                if (userAgent is not null)
                {
                    request.Headers.UserAgent.ParseAdd(userAgent);
                }

                using var other = Factory.AnonymousClient();
                return await CompatCalls.SendAsync(other, request);
            }

            (await UnlockWithTokenAsync("OtherBrowser/1.0")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
            Assert.True(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && s.ScreenLocked, Ct)));
            (await UnlockWithTokenAsync(null)).AssertSuccess("User unlocked");
        }
        finally
        {
            await SaveSectionAsync(SigninSettings.Section, new SigninSettings());
        }
    }

    [Fact]
    public async Task An_account_blocked_during_the_password_check_stays_locked()
    {
        var user = await AddUserAsync(CompatCalls.Unique("blocked"));
        using var client = await Factory.SignedInClientAsync(user);
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock")).AssertSuccess("User locked");
        await UseDirectoryAsync(async () => await Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Locked, true), Ct)));
        try
        {
            (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = Password })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
            Assert.True(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && s.ScreenLocked, Ct)));
            Assert.DoesNotContain(await Factory.AuditAsync(LockCompatEndpoints.UnlockAction), a => a.UserId == user.Id);
        }
        finally
        {
            await StopDirectoryAsync();
        }
    }

    [Fact]
    public async Task A_session_that_expires_during_the_password_check_stays_locked()
    {
        var user = await AddUserAsync(CompatCalls.Unique("expiring"));
        using var client = await Factory.SignedInClientAsync(user);
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock")).AssertSuccess("User locked");

        // The test session lasts an hour; the directory takes "two hours" to answer.
        await UseDirectoryAsync(() =>
        {
            fixture.Clock.Offset = TimeSpan.FromHours(2);
            return Task.CompletedTask;
        });
        try
        {
            (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = Password })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
            Assert.True(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && s.ScreenLocked, Ct)));
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
            await StopDirectoryAsync();
        }
    }

    [Fact]
    public async Task A_password_change_during_the_unlock_check_keeps_the_session_locked()
    {
        var user = await AddUserAsync(CompatCalls.Unique("restamped"));
        using var client = await Factory.SignedInClientAsync(user);
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock")).AssertSuccess("User locked");

        // Like a directory sign-in elsewhere replacing the cached password while this unlock's check is under way.
        await UseDirectoryAsync(async () => await Factory.UpdateAsync(db =>
            db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, User.NewSecurityStamp()), Ct)));
        try
        {
            (await SendAsync(client, HttpMethod.Post, "/api/v2/users/unlock", new { password = Password })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
            Assert.True(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && s.ScreenLocked, Ct)));
            Assert.DoesNotContain(await Factory.AuditAsync(LockCompatEndpoints.UnlockAction), a => a.UserId == user.Id);
        }
        finally
        {
            await StopDirectoryAsync();
        }
    }

    [Fact]
    public async Task An_imported_token_whose_group_changed_while_locked_cannot_unlock()
    {
        var user = await AddUserAsync(CompatCalls.Unique("imported-lock"));
        var name = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Ct));
        var key = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetSigningKeyAsync(Ct));
        var now = DateTimeOffset.UtcNow;
        var token = CompatToken.Create(new CompatTokenClaims(user.Id, user.Username, null, null, "User", GroupLevels.User, null, now, now.AddDays(3)), key);
        var sessionId = HomePort.Import.OrganizrImport.ImportedSessionId(token);
        await Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now.UtcDateTime, Expires = now.AddDays(3).UtcDateTime, LastSeen = now.UtcDateTime, ScreenLocked = true });
            await db.SaveChangesAsync(Ct);
        });

        async Task<CompatResult> UnlockAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/users/unlock", UriKind.Relative)) { Content = JsonContent.Create(new { password = "wrong-on-purpose" }) };
            request.Headers.Add("Cookie", $"{name}={token}");
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, SigninFixture.NewIp());
            using var other = Factory.AnonymousClient();
            return await CompatCalls.SendAsync(other, request);
        }

        // Unlockable while the group is the one the token was issued for (the wrong password only shows it got that far).
        (await UnlockAsync()).AssertError(HttpStatusCode.Unauthorized, "User credentials incorrect");

        await Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.PowerUser), Ct));
        (await UnlockAsync()).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.True(await Factory.QueryAsync(db => db.Sessions.Where(s => s.Id == sessionId).Select(s => s.Revoked).SingleAsync(Ct)));
    }

    [Fact]
    public async Task An_imported_token_whose_group_changes_during_the_unlock_check_stays_locked_and_is_revoked()
    {
        var user = await AddUserAsync(CompatCalls.Unique("imported-slow"));
        var name = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Ct));
        var key = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetSigningKeyAsync(Ct));
        var now = DateTimeOffset.UtcNow;
        var token = CompatToken.Create(new CompatTokenClaims(user.Id, user.Username, null, null, "User", GroupLevels.User, null, now, now.AddDays(3)), key);
        var sessionId = HomePort.Import.OrganizrImport.ImportedSessionId(token);
        await Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now.UtcDateTime, Expires = now.AddDays(3).UtcDateTime, LastSeen = now.UtcDateTime, ScreenLocked = true });
            await db.SaveChangesAsync(Ct);
        });

        // An admin moves the account to another group while the directory is still "answering" the unlock's password check.
        await UseDirectoryAsync(async () => await Factory.UpdateAsync(db =>
            db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.PowerUser), Ct)));
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/users/unlock", UriKind.Relative)) { Content = JsonContent.Create(new { password = Password }) };
            request.Headers.Add("Cookie", $"{name}={token}");
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, SigninFixture.NewIp());
            using var other = Factory.AnonymousClient();
            (await CompatCalls.SendAsync(other, request)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");

            var session = await Factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.Id == sessionId, Ct));
            Assert.True(session.ScreenLocked);
            Assert.True(session.Revoked);
            Assert.DoesNotContain(await Factory.AuditAsync(LockCompatEndpoints.UnlockAction), a => a.UserId == user.Id);
        }
        finally
        {
            await StopDirectoryAsync();
        }
    }

    [Fact]
    public async Task A_request_that_straddles_an_unlock_keeps_the_session_cookies()
    {
        var user = await AddUserAsync(CompatCalls.Unique("straddle"));
        using var client = Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        (string Name, string Value) homePort, compat;
        using (var login = await SigninFixture.CompatLoginAsync(client, ip, ("username", user.Username), ("password", Password)))
        {
            homePort = SigninFixture.FindCookie(login, AuthSetup.CookieName)!.Value;
            compat = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix)!.Value;
        }

        var sessionId = await Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        foreach (var cookie in new[] { homePort, compat })
        {
            await Factory.UpdateAsync(db => db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, true), Ct));
            // The unlock commits right after this request's first read of the session found it locked.
            var unlocked = fixture.SessionReads.Arm(sessionId, () => Factory.UpdateAsync(db =>
                db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, false), Ct)));

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/token/me", UriKind.Relative));
            request.Headers.Add("Cookie", $"{cookie.Name}={cookie.Value}");
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
            using var other = Factory.AnonymousClient();
            using var response = await other.SendAsync(request, Ct);

            Assert.True(unlocked.IsCompleted, cookie.Name);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain(SigninFixture.SetCookies(response), c => c.StartsWith(cookie.Name + "=", StringComparison.Ordinal));
        }

        Assert.False(await Factory.QueryAsync(db => db.Sessions.Where(s => s.Id == sessionId).Select(s => s.Revoked).SingleAsync(Ct)));
    }

    // ---- Registration ----

    [Fact]
    public async Task Registration_follows_the_self_service_rules_and_signs_the_new_account_in()
    {
        await SaveSettingsAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOff });
        using var client = Factory.AnonymousClient();
        var name = CompatCalls.Unique("joiner");
        var fields = new Dictionary<string, string> { ["email"] = name + "@example.test", ["username"] = name, ["password"] = Password, ["registrationPassword"] = "family-only" };
        (await RegisterAsync(client, fields)).AssertError(HttpStatusCode.UnprocessableEntity, "Registration is not enabled");

        await SaveSettingsAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationPassword, RegistrationVerifyEmail = false });
        await SetSecretAsync(SelfServiceSettings.RegistrationPasswordSecret, "family-only");

        foreach (var (key, label) in new[] { ("email", "Email"), ("username", "Username"), ("password", "Password"), ("registrationPassword", "Registration Password") })
        {
            (await RegisterAsync(client, fields.Where(f => f.Key != key).ToDictionary())).AssertError(HttpStatusCode.UnprocessableEntity, $"{label} was not supplied");
        }

        (await RegisterAsync(client, new(fields) { ["registrationPassword"] = "guess" })).AssertError(HttpStatusCode.Unauthorized, "Registration Password was incorrect");
        (await RegisterAsync(client, new(fields) { ["password"] = "short" })).AssertError(HttpStatusCode.Conflict, "Password must be at least 8 characters");
        (await RegisterAsync(client, new(fields) { ["email"] = "not-an-address" })).AssertError(HttpStatusCode.Conflict, "Email is not a valid email");
        Assert.False(await Factory.QueryAsync(db => db.Users.AnyAsync(u => u.Username == name, Ct)));

        (await RegisterAsync(client, fields)).AssertSuccess("User created");
        var user = await Factory.QueryAsync(db => db.Users.SingleAsync(u => u.Username == name, Ct));
        Assert.Equal(Registration.AuthSource, user.AuthSource);
        Assert.Equal(GroupLevels.User, user.GroupId);
        var me = await SendAsync(client, HttpMethod.Get, "/api/v2/token/me");
        Assert.True(me.Data.GetProperty("loggedin").GetBoolean());
        Assert.Equal(name, me.Data.GetProperty("username").GetString());

        using var other = Factory.AnonymousClient();
        (await RegisterAsync(other, new(fields) { ["email"] = "else-" + name + "@example.test" })).AssertError(HttpStatusCode.Conflict, $"Username: {name} is already taken");
    }

    [Fact]
    public async Task Registration_attempts_are_limited_per_address()
    {
        await SaveSettingsAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        using var client = Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        for (var i = 0; i < Registration.AttemptsPerAddress; i++)
        {
            (await RegisterAsync(client, new() { ["email"] = "bad", ["username"] = "flood-" + i, ["password"] = Password }, ip)).AssertError(HttpStatusCode.Conflict, "Email is not a valid email");
        }

        (await RegisterAsync(client, new() { ["email"] = "flood@example.test", ["username"] = "flood-ok", ["password"] = Password }, ip))
            .AssertError(HttpStatusCode.TooManyRequests, "Too many requests. Try again later.");
    }

    // ---- Plex and Emby ----

    [Fact]
    public async Task Plex_servers_are_listed_for_admins_without_any_token()
    {
        var coAdmin = await Factory.AddUserAsync(CompatCalls.Unique("plex-co"), GroupLevels.CoAdmin);
        using (var coClient = await Factory.SignedInClientAsync(coAdmin))
        {
            (await SendAsync(coClient, HttpMethod.Get, "/api/v2/plex/servers")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }

        var admin = await Factory.AddUserAsync(CompatCalls.Unique("plex-admin"), GroupLevels.Admin);
        using var client = await Factory.SignedInClientAsync(admin);
        await SetSecretAsync(PlexSettings.TokenSecret, null);
        (await SendAsync(client, HttpMethod.Get, "/api/v2/plex/servers")).AssertError(HttpStatusCode.UnprocessableEntity, "Plex Token not setup");

        await SetSecretAsync(PlexSettings.TokenSecret, PlexToken);
        var listed = await SendAsync(client, HttpMethod.Get, "/api/v2/plex/servers");
        listed.AssertSuccess(null);
        var servers = listed.Data.EnumerateArray().ToList();
        Assert.Equal(["Home server", "Friend's server"], servers.Select(s => s.GetProperty("name").GetString()));
        Assert.Equal("aaaa1111", servers[0].GetProperty("machineIdentifier").GetString());
        Assert.True(servers[0].GetProperty("owned").GetBoolean());
        Assert.False(servers[1].GetProperty("owned").GetBoolean());
        Assert.DoesNotContain(FakePlexResources.ServerAccessToken, listed.Data.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(PlexToken, listed.Data.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.10", listed.Data.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(PlexToken, fixture.PlexTv.LastToken);

        fixture.PlexTv.Refuse = true;
        try
        {
            (await SendAsync(client, HttpMethod.Get, "/api/v2/plex/servers")).AssertError(HttpStatusCode.UnprocessableEntity, "plex.tv refused the Plex token");
        }
        finally
        {
            fixture.PlexTv.Refuse = false;
        }
    }

    [Fact]
    public async Task Creating_plex_and_emby_accounts_is_not_offered()
    {
        using var guest = Factory.AnonymousClient();
        (await SendAsync(guest, HttpMethod.Post, "/api/v2/plex/register", new { username = "x", email = "x@example.test", password = Password }))
            .AssertError(HttpStatusCode.NotImplemented, "Creating plex.tv accounts is not available in HomePort");
        (await SendAsync(guest, HttpMethod.Post, "/api/v2/emby/register", new { username = "x", email = "x@example.test", password = Password }))
            .AssertError(HttpStatusCode.NotImplemented, "Creating Emby accounts is not available in HomePort");
    }

    // ---- helpers ----

    private async Task<User> AddUserAsync(string username, int groupId = GroupLevels.User)
    {
        var user = new User { Username = username, Email = username + "@example.test", GroupId = groupId, Created = DateTime.UtcNow };
        user.PasswordHash = LocalPasswords.Hash(user, Password);
        await Factory.UpdateAsync(async db =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });
        return user;
    }

    private static async Task<(string Secret, List<string> RecoveryCodes)> EnableAsync(HttpClient client)
    {
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;
        var saved = await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, code = CodeNow(secret) });
        saved.AssertSuccess("2FA enabled");
        return (secret, [.. saved.Data.GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)]);
    }

    private static string CodeNow(string secret) => Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));

    /// <summary>A code no step near now has, so it's wrong whenever the test runs.</summary>
    private static string WrongCode(string secret)
    {
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        var near = Enumerable.Range(-2, 5).Select(offset => Totp.Code(secret, step + offset)).ToHashSet();
        return Enumerable.Range(0, 1000).Select(n => n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).First(code => !near.Contains(code));
    }

    private Task<bool> HasTwoFactorAsync(int userId) =>
        Factory.QueryAsync(db => db.Secrets.AnyAsync(s => s.Name == PasswordSignIn.TotpSecretName(userId), Ct));

    private async Task<string?> SecretAsync(string name)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(name, Ct);
    }

    private async Task SetSecretAsync(string name, string? value)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        if (value is null)
        {
            await secrets.RemoveAsync(name, Ct);
        }
        else
        {
            await secrets.SetAsync(name, value, Ct);
        }
    }

    /// <summary>
    /// Sign-in asks a (fake) directory first, which refuses everyone, then the HomePort password; <paramref name="duringBind"/>
    /// runs while the directory is "answering", between the unlock's session check and its password check.
    /// </summary>
    private async Task UseDirectoryAsync(Func<Task> duringBind)
    {
        fixture.Ldap.DuringBind = duringBind;
        await SaveSectionAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" });
    }

    private async Task StopDirectoryAsync()
    {
        fixture.Ldap.DuringBind = null;
        await SaveSectionAsync(LdapSettings.Section, new LdapSettings());
    }

    /// <summary>A forward-auth check (<c>/api/v2/auth/4</c>) with <paramref name="client"/>'s cookies, or with only <paramref name="cookie"/>.</summary>
    private async Task<HttpStatusCode> GateAsync(HttpClient? client, (string Name, string Value)? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/auth/4", UriKind.Relative));
        using var other = client is null ? Factory.AnonymousClient() : null;
        if (cookie is { } only)
        {
            request.Headers.Add("Cookie", $"{only.Name}={only.Value}");
        }

        using var response = await (client ?? other!).SendAsync(request, Ct);
        return response.StatusCode;
    }

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private async Task SaveSettingsAsync(SelfServiceSettings settings) => await SaveSectionAsync(SelfServiceSettings.Section, settings);

    private async Task SaveSectionAsync<T>(string section, T settings)
        where T : class
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, settings, Ct);
    }

    private static Task<CompatResult> RegisterAsync(HttpClient client, Dictionary<string, string> fields, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/users/register", UriKind.Relative)) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip ?? SigninFixture.NewIp());
        return CompatCalls.SendAsync(client, request);
    }

    private static Task<CompatResult> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, string? ip = null)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip ?? SigninFixture.NewIp());
        return CompatCalls.SendAsync(client, request);
    }
}

/// <summary>plex.tv's resource list (<c>api/v2/resources</c>) in memory, with synthetic servers, a player and tokens.</summary>
internal sealed class FakePlexResources : HttpMessageHandler
{
    public const string ServerAccessToken = "server-access-token-secret";

    public bool Refuse { get; set; }

    public string? LastToken { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("https://plex.tv/api/v2/resources?includeHttps=1", request.RequestUri!.ToString());
        LastToken = request.Headers.TryGetValues("X-Plex-Token", out var values) ? values.Single() : null;
        if (Refuse)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }

        object[] resources =
        [
            new { name = "Friend's server", clientIdentifier = "bbbb2222", provides = "server", owned = false, presence = true, productVersion = "1.40", platform = "Linux", accessToken = ServerAccessToken },
            new { name = "Living room TV", clientIdentifier = "cccc3333", provides = "player,client", owned = true, presence = true, accessToken = ServerAccessToken },
            new
            {
                name = "Home server", clientIdentifier = "aaaa1111", provides = "server", owned = true, presence = true, productVersion = "1.41", platform = "Windows", accessToken = ServerAccessToken,
                connections = new[] { new { uri = "https://192.0.2.10:32400", local = true } },
            },
        ];
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(resources), Encoding.UTF8, "application/json"),
        });
    }
}
