using System.Text;
using HomePort.Web.Auth;

namespace HomePort.Tests;

public sealed class SigninUnitTests
{
    // RFC 6238 appendix B, SHA-1, last six digits.
    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Totp_matches_the_rfc_test_vectors(long unixSeconds, string expected)
    {
        var secret = Totp.ToBase32(Encoding.ASCII.GetBytes("12345678901234567890"));

        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", secret);
        Assert.Equal(expected, Totp.Code(secret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))));
    }

    [Fact]
    public void Totp_accepts_one_step_either_side_and_never_an_older_step()
    {
        var secret = Totp.NewSecret();
        var now = DateTimeOffset.UtcNow;
        var step = Totp.StepAt(now);

        Assert.Equal(step - 1, Totp.Match(secret, Totp.Code(secret, step - 1), now, null));
        Assert.Equal(step + 1, Totp.Match(secret, Totp.Code(secret, step + 1), now, null));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step - 2), now, null));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step), now, step));
        Assert.Null(Totp.Match(secret, "12345", now, null));
    }

    [Fact]
    public void Recovery_codes_work_once()
    {
        var codes = Totp.NewRecoveryCodes();
        var stored = Totp.HashRecoveryCodes(codes);

        var remaining = Totp.UseRecoveryCode(stored, codes[3].ToUpperInvariant());

        Assert.Equal(10, codes.Distinct().Count());
        Assert.DoesNotContain(codes[3], stored, StringComparison.Ordinal);
        Assert.NotNull(remaining);
        Assert.Equal(9, remaining.Split(' ').Length);
        Assert.Null(Totp.UseRecoveryCode(remaining, codes[3]));
        Assert.Null(Totp.UseRecoveryCode(stored, "not-a-code!"));
    }

    [Theory]
    [InlineData("homepage.example.com", ".example.com")]
    [InlineData("example.com", ".example.com")]
    [InlineData("www.example.com", ".example.com")]
    [InlineData("example.co.uk", ".example.co.uk")]
    [InlineData("home.myds.me", ".home.myds.me")]
    [InlineData("portal.home.example.com", ".home.example.com")]
    [InlineData("a.b.c.d.e", ".b.c.d")]
    [InlineData("a.b.myds.me", ".a.b.myds.me")]
    [InlineData("localhost", null)]
    [InlineData("10.0.0.5", null)]
    [InlineData("[::1]", null)]
    public void The_suggested_cookie_domain_follows_the_spec(string host, string? expected) =>
        Assert.Equal(expected, CompatCookies.SuggestCookieDomain(host));

    [Theory]
    [InlineData("homepage.example.com", ".example.com")]
    [InlineData("home.myds.me", ".home.myds.me")]
    [InlineData("portal.services.home.example.com", null)]
    [InlineData("a.b.c.d.e", null)]
    [InlineData("example-nas.synology.me", null)]
    [InlineData("example.com", ".example.com")]
    [InlineData("localhost", null)]
    [InlineData("10.0.0.5", null)]
    public void Only_cookie_domains_the_host_is_in_are_suggested(string host, string? expected) =>
        Assert.Equal(expected, CompatCookies.UsableCookieDomainSuggestion(host));

    [Theory]
    [InlineData("/admin", true)]
    [InlineData("/", true)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("https://homeport.example", false)]
    [InlineData("admin", false)]
    public void Local_return_paths_are_single_slash_paths(string value, bool expected) =>
        Assert.Equal(expected, ReturnUrls.IsLocalPath(value));

    [Theory]
    [InlineData("sonarr.example.com", "sonarr.example.com", true)]
    [InlineData("Sonarr.Example.com", "sonarr.example.com", true)]
    [InlineData("sonarr.example.com", "*.example.com", true)]
    [InlineData("sonarr.example.com", ".example.com", true)]
    [InlineData("example.com", "*.example.com", false)]
    [InlineData("evilexample.com", "*.example.com", false)]
    [InlineData("sonarr.example.com.evil.test", "*.example.com", false)]
    public void Return_host_patterns_match_hosts_and_subdomains(string host, string pattern, bool expected) =>
        Assert.Equal(expected, ReturnUrls.HostMatches(host, pattern));

    [Fact]
    public void Ldap_lookups_escape_the_login_name_and_drop_the_domain()
    {
        Assert.Equal("(|(sAMAccountName=alice)(userPrincipalName=alice)(mail=alice)(uid=alice))", LdapFilter.ForLoginName("CORP\\alice"));
        Assert.Equal(@"a\2a\28b\29\5c", LdapFilter.Escape("a*(b)\\"));
    }

    [Fact]
    public void Ldap_hosts_use_the_first_hosts_port_and_scheme()
    {
        var (hosts, port, ssl) = new LdapSettings { Hosts = ["ldaps://dc1.corp.test:1636", "dc2.corp.test"] }.Endpoints();
        var (_, plainPort, plainSsl) = new LdapSettings { Hosts = ["dc1.corp.test, dc2.corp.test"] }.Endpoints();
        var (_, sslPort, _) = new LdapSettings { Hosts = ["dc1.corp.test"], UseSsl = true }.Endpoints();

        Assert.Equal(["dc1.corp.test", "dc2.corp.test"], hosts);
        Assert.Equal(1636, port);
        Assert.True(ssl);
        Assert.Equal(389, plainPort);
        Assert.False(plainSsl);
        Assert.Equal(636, sslPort);
    }

    [Fact]
    public void Compat_tokens_must_be_signed_current_and_untampered()
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new CompatTokenClaims(7, "alice", "alice@example.test", null, "User", 4, "session-1", now, now.AddDays(1));
        var token = CompatToken.Create(claims, "install-key");
        var parts = token.Split('.');
        var promoted = CompatToken.Create(claims with { GroupId = 0 }, "install-key").Split('.')[1];

        Assert.Equal(claims with { IssuedAt = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds()), Expires = DateTimeOffset.FromUnixTimeSeconds(now.AddDays(1).ToUnixTimeSeconds()) }, CompatToken.Read(token, "install-key", now));
        Assert.Null(CompatToken.Read(token, "other-key", now));
        Assert.Null(CompatToken.Read(token, "install-key", now.AddDays(2)));
        Assert.Null(CompatToken.Read(parts[0] + "." + promoted + "." + parts[2], "install-key", now));
        Assert.Null(CompatToken.Read(token[..^2], "install-key", now));
        Assert.Null(CompatToken.Read("not a token", "install-key", now));
    }

    [Fact]
    public void A_lockout_longer_than_the_counting_window_lasts_its_full_length()
    {
        var clock = new ManualClock();
        var throttle = new SignInThrottle(clock);
        var settings = new SigninSettings { MaxLoginAttempts = 3, LockoutMs = (int)TimeSpan.FromHours(1).TotalMilliseconds };
        var account = SignInThrottle.AccountKey(42);

        var locks = Enumerable.Range(0, 3).Select(_ => throttle.RecordFailure("10.9.0.1", account, settings)).ToList();
        clock.Advance(TimeSpan.FromMinutes(40));
        throttle.Prune(clock.GetUtcNow());
        var after40Minutes = throttle.IsLockedOut("10.9.0.2", account);
        clock.Advance(TimeSpan.FromMinutes(21));
        var after61Minutes = throttle.IsLockedOut("10.9.0.2", account);
        throttle.Prune(clock.GetUtcNow());

        Assert.Equal([false, false, true], locks);
        Assert.True(after40Minutes);
        Assert.False(after61Minutes);
        Assert.Equal(0, throttle.TrackedCount);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public void Co_admins_only_change_the_sign_in_pages_wording()
    {
        var stored = new SigninSettings { MaxLoginAttempts = 5, LockoutMs = 60000, RememberMeDays = 7, ReturnHosts = ["sonarr.example.com"], Title = "Old" };
        var submitted = new SigninSettings
        {
            MaxLoginAttempts = 1000, LockoutMs = 0, RememberMeDays = 365, ReturnHosts = ["*.evil.example"], MatchUserIp = true,
            Title = "Welcome", Text = "Hi", Layout = SigninSettings.LayoutClassic, ResetUrl = "https://reset.example", NewTab = false,
            ForgotUsernameUrl = "https://username.example", ForgotUsernameText = "Lost it?",
        };

        stored.CopyPageTextFrom(submitted);

        Assert.Equal(("Welcome", "Hi", SigninSettings.LayoutClassic, "Lost it?", false), (stored.Title, stored.Text, stored.Layout, stored.ForgotUsernameText, stored.NewTab));
        // Where the links lead is an Admin's to say.
        Assert.Equal((new SigninSettings().ResetUrl, new SigninSettings().ForgotUsernameUrl), (stored.ResetUrl, stored.ForgotUsernameUrl));
        Assert.Equal((5, 60000, 7, false), (stored.MaxLoginAttempts, stored.LockoutMs, stored.RememberMeDays, stored.MatchUserIp));
        Assert.Equal(["sonarr.example.com"], stored.ReturnHosts);
    }

    [Fact]
    public void The_throttle_stays_bounded_and_never_evicts_a_running_lockout()
    {
        var clock = new ManualClock();
        var throttle = new SignInThrottle(clock, maxTracked: 10);
        var settings = new SigninSettings { MaxLoginAttempts = 2, LockoutMs = (int)TimeSpan.FromHours(1).TotalMilliseconds };
        var victim = SignInThrottle.AccountKey(1);
        throttle.RecordFailure(null, victim, settings);
        throttle.RecordFailure(null, victim, settings);

        for (var i = 0; i < 1000; i++)
        {
            throttle.RecordFailure(null, SignInThrottle.AccountKey("spray-" + i), settings);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        // Ten junk keys at most, plus the known account, which is never evicted.
        Assert.True(throttle.TrackedCount <= 11);
        Assert.True(throttle.IsLockedOut(null, victim));
    }

    [Fact]
    public void Flooding_junk_names_never_resets_a_known_accounts_failures()
    {
        var clock = new ManualClock();
        var throttle = new SignInThrottle(clock, maxTracked: 10);
        var settings = new SigninSettings { MaxLoginAttempts = 3, LockoutMs = 60_000 };
        var account = SignInThrottle.AccountKey(7);
        throttle.RecordFailure("10.9.0.1", account, settings);
        throttle.RecordFailure("10.9.0.2", account, settings);

        for (var i = 0; i < 500; i++)
        {
            throttle.RecordFailure("10.8." + (i / 250) + "." + (i % 250), SignInThrottle.AccountKey("junk-" + i), settings);
        }

        Assert.Equal(2, throttle.FailureCount(account));
        Assert.False(throttle.IsLockedOut(null, account));
        Assert.True(throttle.RecordFailure("10.9.0.3", account, settings));
        Assert.True(throttle.IsLockedOut(null, account));
    }

    [Fact]
    public void A_table_full_of_lockouts_refuses_new_names_instead_of_not_counting_them()
    {
        var clock = new ManualClock();
        var throttle = new SignInThrottle(clock, maxTracked: 3);
        var settings = new SigninSettings { MaxLoginAttempts = 1, LockoutMs = (int)TimeSpan.FromMinutes(5).TotalMilliseconds };
        foreach (var name in new[] { "a", "b", "c" })
        {
            throttle.RecordFailure(null, SignInThrottle.AccountKey(name), settings);
        }

        var newcomer = SignInThrottle.AccountKey("newcomer");
        var refusedBefore = throttle.IsLockedOut(null, newcomer);
        var countedAsLocked = throttle.RecordFailure(null, newcomer, settings);
        var knownAccountStillCounted = throttle.RecordFailure(null, SignInThrottle.AccountKey(3), new SigninSettings { MaxLoginAttempts = 5 });
        clock.Advance(TimeSpan.FromMinutes(6));

        Assert.True(refusedBefore);
        Assert.True(countedAsLocked);
        Assert.False(knownAccountStillCounted);
        Assert.Equal(1, throttle.FailureCount(SignInThrottle.AccountKey(3)));
        // Once the lockouts end there is room again.
        Assert.False(throttle.IsLockedOut(null, newcomer));
    }

    [Fact]
    public void Two_factor_challenges_are_capped_per_account_and_in_total()
    {
        var clock = new ManualClock();
        var pending = new TwoFactorPending(clock, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), maxTotal: 5);
        TwoFactorPending.Entry For(int userId) => new(userId, "local", false, false, "/", "stamp");

        var firstOfUser1 = pending.Add(For(1), "pw-1")!;
        var more = Enumerable.Range(0, 3).Select(_ => pending.Add(For(1), "pw-1")).ToList();
        var user2 = pending.Add(For(2), "pw-2");
        var user3 = pending.Add(For(3), "pw-3");
        var refused = pending.Add(For(4), "pw-4");
        clock.Advance(TimeSpan.FromMinutes(6));
        var afterExpiry = pending.Add(For(4), "pw-4");

        Assert.Null(pending.Get(firstOfUser1));
        Assert.All(more, key => Assert.NotNull(key));
        Assert.NotNull(user2);
        Assert.NotNull(user3);
        Assert.Null(refused);
        Assert.NotNull(afterExpiry);
        Assert.Equal(1, pending.Count);
        Assert.Equal("pw-4", pending.Take(afterExpiry!));
        Assert.Null(pending.Take(afterExpiry!));
    }

    [Fact]
    public void A_two_factor_challenges_password_is_only_handed_out_once_and_not_after_expiry()
    {
        var clock = new ManualClock();
        var pending = new TwoFactorPending(clock, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        var key = pending.Add(new TwoFactorPending.Entry(9, "local", false, false, "/", "stamp"), "Secret-pass-1")!;

        clock.Advance(TimeSpan.FromMinutes(6));

        Assert.Null(pending.Get(key));
        Assert.Null(pending.Take(key));
    }

    [Fact]
    public void Imported_bcrypt_hashes_verify_and_ask_for_a_rehash()
    {
        var user = new OwnWaters.Identity.User { Username = "imported" };
        user.PasswordHash = "$2y$" + BCrypt.Net.BCrypt.HashPassword("Imported-pass-9", 4)[4..];

        Assert.True(LocalPasswords.Verify(user, "Imported-pass-9", out var rehash));
        Assert.True(rehash);
        Assert.False(LocalPasswords.Verify(user, "wrong", out _));

        user.PasswordHash = LocalPasswords.Hash(user, "Fresh-pass-1");
        Assert.True(LocalPasswords.Verify(user, "Fresh-pass-1", out rehash));
        Assert.False(rehash);
    }
}
