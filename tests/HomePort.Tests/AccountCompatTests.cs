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

        public HomePortFactory Factory { get; }

        public Fixture() => Factory = new HomePortFactory
        {
            ConfigureServices = services => services.AddHttpClient<PlexTvClient>().ConfigurePrimaryHttpMessageHandler(() => PlexTv),
        };

        public void Dispose() => Factory.Dispose();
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
        var created = await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google");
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
        var again = await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google");
        again.AssertError(HttpStatusCode.Conflict, "2FA is already enabled");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, again.Data.ValueKind);
        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, code = CodeNow(secret) })).AssertError(HttpStatusCode.Conflict, "2FA is already enabled");

        // Sign-in now asks for the code.
        using var anonymous = Factory.AnonymousClient();
        using var login = await SigninFixture.CompatLoginAsync(anonymous, SigninFixture.NewIp(), ("username", user.Username), ("password", Password));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, login.StatusCode);
    }

    [Fact]
    public async Task Saving_with_a_code_works_without_a_separate_check()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-put"));
        using var client = await Factory.SignedInClientAsync(user);
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google")).Data.GetProperty("secret").GetString()!;

        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret = secret.ToLowerInvariant(), code = CodeNow(secret) })).AssertSuccess("2FA enabled");

        Assert.True(await HasTwoFactorAsync(user.Id));
    }

    [Fact]
    public async Task Set_up_codes_are_limited_per_account()
    {
        var user = await AddUserAsync(CompatCalls.Unique("tfa-brute"));
        using var client = await Factory.SignedInClientAsync(user);
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google")).Data.GetProperty("secret").GetString()!;

        for (var i = 0; i < TwoFactorCompatEndpoints.CodesPerWindow; i++)
        {
            (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = WrongCode(secret) })).AssertError(HttpStatusCode.UnprocessableEntity, "Wrong 2FA");
        }

        (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = CodeNow(secret) })).AssertError(HttpStatusCode.TooManyRequests, "Too many requests. Try again later.");
        (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret, code = CodeNow(secret) })).AssertError(HttpStatusCode.TooManyRequests, "Too many requests. Try again later.");
        Assert.False(await HasTwoFactorAsync(user.Id));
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
        using (var login = await SigninFixture.CompatLoginAsync(client, ip, ("username", user.Username), ("password", Password)))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        (await SendAsync(client, HttpMethod.Get, "/api/v2/users")).AssertSuccess(null);
        (await SendAsync(client, HttpMethod.Post, "/api/v2/users/lock", ip: ip)).AssertSuccess("User locked");
        Assert.True(await Factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && s.ScreenLocked, Ct)));

        // The API, forward auth and the portal all treat the browser as signed out, but its session cookie stays.
        (await SendAsync(client, HttpMethod.Get, "/api/v2/users")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        using (var me = await client.GetAsync(new Uri("/api/v2/token/me", UriKind.Relative), Ct))
        {
            Assert.Contains("\"loggedin\":false", await me.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.DoesNotContain(SigninFixture.SetCookies(me), c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal) || c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal));
        }

        using (var gate = await client.GetAsync(new Uri("/api/v2/auth/4", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, gate.StatusCode);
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
        using (var gate = await client.GetAsync(new Uri("/api/v2/auth/4", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, gate.StatusCode);
        }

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

            // Locked counts as signed out, so the Plex token cookie goes as a stale one.
            using (var stale = await client.GetAsync(new Uri("/api/v2/token/me", UriKind.Relative), Ct))
            {
                Assert.Contains(SigninFixture.SetCookies(stale), c => c.StartsWith("mpt=;", StringComparison.Ordinal));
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
        var secret = (await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google")).Data.GetProperty("secret").GetString()!;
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
