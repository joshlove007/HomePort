using System.Net;
using System.Text.RegularExpressions;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Oidc;

/// <summary>Signing out together with the provider: RP-initiated, back-channel and front-channel logout.</summary>
public sealed partial class OidcLogoutTests : IDisposable
{
    private const string BackChannel = "/api/v2/oidc/keycloak/backchannel-logout";
    private const string FrontChannel = "/api/v2/oidc/keycloak/frontchannel-logout";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task A_valid_logout_token_ends_the_providers_session_with_that_sid()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = "sid-1" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.True(await RevokedAsync());
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "signout.oidc-backchannel" && a.SessionId != null, Ct)));
    }

    [Fact]
    public async Task A_logout_token_naming_only_the_person_ends_their_sessions_from_this_provider()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sub"] = "sub-alice" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await RevokedAsync());
    }

    [Fact]
    public async Task A_logout_token_naming_a_person_without_sessions_still_ends_their_waiting_two_factor_step()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
        var before = await _test.WithDbAsync(db => db.Users.Select(u => u.SecurityStamp).SingleAsync(Ct));

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sub"] = "sub-alice" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(before, await _test.WithDbAsync(db => db.Users.Select(u => u.SecurityStamp).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_logout_token_for_homeport_and_another_app_is_accepted_without_azp()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = "sid-1", ["aud"] = new[] { FakeIdp.ClientId, "another-app" } }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await RevokedAsync());
    }

    public static TheoryData<string, bool> BadTokens => new()
    {
        { "signed by a key the provider doesn't publish", true },
        { "nonce", false },
        { "events", false },
        { "no jti", false },
        { "no sid or sub", false },
        { "old", false },
        { "another audience", false },
    };

    [Theory]
    [MemberData(nameof(BadTokens))]
    public async Task A_logout_token_that_fails_a_check_is_refused_and_ends_nothing(string problem, bool wrongKey)
    {
        await SignedInAsync(p => p.BackChannelLogout = true);
        Dictionary<string, object?> claims = problem switch
        {
            "nonce" => new() { ["sid"] = "sid-1", ["nonce"] = "abc" },
            "events" => new() { ["sid"] = "sid-1", ["events"] = new Dictionary<string, object> { ["http://schemas.openid.net/event/something-else"] = new Dictionary<string, object>() } },
            "no jti" => new() { ["sid"] = "sid-1", ["jti"] = null },
            "no sid or sub" => [],
            "old" => new() { ["sid"] = "sid-1", ["iat"] = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds() },
            "another audience" => new() { ["sid"] = "sid-1", ["aud"] = "another-app" },
            _ => new() { ["sid"] = "sid-1" },
        };

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(claims, wrongKey));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("\"error\":\"invalid_request\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.False(await RevokedAsync());
    }

    [Fact]
    public async Task A_logout_token_sent_twice_is_refused_the_second_time()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);
        var token = _test.Idp.LogoutToken(new() { ["sid"] = "another-sid" });

        using var first = await PostLogoutAsync(token);
        using var again = await PostLogoutAsync(token);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    [Fact]
    public async Task A_logout_that_couldnt_be_saved_takes_the_same_token_when_the_provider_retries()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);
        var token = _test.Idp.LogoutToken(new() { ["sid"] = "sid-1" });

        // The database refuses the save (busy, say): nothing is ended, and the token isn't used up.
        _test.Saves.Before = _ => throw new DbUpdateException("The database is busy.");
        try
        {
            using var failed = await PostLogoutAsync(token);
            Assert.NotEqual(HttpStatusCode.OK, failed.StatusCode);
        }
        catch (DbUpdateException)
        {
            // The test server hands the app's exception straight to the caller.
        }
        finally
        {
            _test.Saves.Before = null;
        }

        Assert.False(await RevokedAsync());

        using var retried = await PostLogoutAsync(token);
        using var again = await PostLogoutAsync(token);

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.True(await RevokedAsync());
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    [Fact]
    public async Task A_logout_token_for_an_unknown_session_is_accepted_and_ends_nothing()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = "nobody-has-this" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(await RevokedAsync());
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "signout.oidc-backchannel" && a.SessionId == null, Ct)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task While_the_key_list_is_down_logout_tokens_dont_each_ask_the_provider_again(bool maintenancePage)
    {
        await _test.ConfigureAsync(provider: p => p.BackChannelLogout = true);
        (_test.Idp.JwksDown, _test.Idp.JwksHtml) = (!maintenancePage, maintenancePage);

        using var first = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = "sid-1" }));
        using var second = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = "sid-2" }));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable), (first.StatusCode, second.StatusCode));
        Assert.Equal(1, _test.Idp.JwksRequests);
    }

    [Fact]
    public async Task Logout_endpoints_are_not_there_while_switched_off()
    {
        await SignedInAsync();
        using var client = _test.Client();

        using var backChannel = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = "sid-1" }));
        using var frontChannel = await client.GetAsync(new Uri($"{FrontChannel}?iss={Uri.EscapeDataString(FakeIdp.Issuer)}&sid=sid-1", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, backChannel.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, frontChannel.StatusCode);
        Assert.False(await RevokedAsync());
    }

    [Fact]
    public async Task Front_channel_logout_ends_the_session_with_that_sid_and_only_the_provider_may_frame_it()
    {
        await SignedInAsync(p => p.FrontChannelLogout = true);
        using var client = _test.Client();

        using var response = await client.GetAsync(new Uri($"{FrontChannel}?iss={Uri.EscapeDataString(FakeIdp.Issuer)}&sid=sid-1", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("frame-ancestors https://idp.test", string.Join(";", response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("X-Frame-Options"));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.True(await RevokedAsync());
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "signout.oidc-frontchannel" && a.SessionId != null, Ct)));
    }

    [Theory]
    [InlineData("?iss=https%3A%2F%2Fevil.test&sid=sid-1", HttpStatusCode.BadRequest)]
    [InlineData("?iss=https%3A%2F%2Fidp.test", HttpStatusCode.BadRequest)]
    [InlineData("?sid=sid-2", HttpStatusCode.OK)]
    public async Task Front_channel_logout_needs_the_providers_issuer_and_a_matching_sid(string query, HttpStatusCode status)
    {
        await SignedInAsync(p => p.FrontChannelLogout = true);
        using var client = _test.Client();

        using var response = await client.GetAsync(new Uri(FrontChannel + query, UriKind.Relative), Ct);

        Assert.Equal(status, response.StatusCode);
        Assert.False(await RevokedAsync());
    }

    [Fact]
    public void Only_refused_requests_count_against_an_address_and_an_ipv6_64_is_one_address()
    {
        var time = new ShiftedTime();
        var limiter = new OidcLogoutLimiter(time);
        var noisy = IPAddress.Parse("192.0.2.7");
        var noisyNetwork = IPAddress.Parse("2001:db8:1:2::1");

        for (var i = 0; i < OidcLogoutLimiter.PerAddress; i++)
        {
            Assert.False(limiter.IsBlocked(noisy));
            limiter.RecordFailure(noisy);
            limiter.RecordFailure(noisyNetwork);
        }

        Assert.True(limiter.IsBlocked(noisy));
        Assert.False(limiter.IsBlocked(IPAddress.Parse("192.0.2.8")));
        Assert.True(limiter.IsBlocked(IPAddress.Parse("2001:db8:1:2::ffff")));
        Assert.False(limiter.IsBlocked(IPAddress.Parse("2001:db8:1:3::1")));
        time.Offset = TimeSpan.FromMinutes(1);
        Assert.False(limiter.IsBlocked(noisy));
    }

    [Fact]
    public async Task An_address_that_sends_too_many_bad_logout_tokens_is_turned_away()
    {
        await SignedInAsync(p => p.BackChannelLogout = true);

        for (var i = 0; i < OidcLogoutLimiter.PerAddress; i++)
        {
            using var refused = await PostLogoutAsync("not-a-token");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using var limited = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = "sid-1" }));

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.False(await RevokedAsync());
    }

    [Fact]
    public async Task Signing_out_goes_on_to_the_providers_end_session_endpoint()
    {
        _test.Idp.Discovery["end_session_endpoint"] = FakeIdp.Issuer + "/logout";
        var client = await SignedInAsync(p => p.SignOutAtProvider = true);
        Assert.NotNull((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).IdTokenHint);
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var token = WebUtility.HtmlDecode(TokenInput().Match(home).Groups["value"].Value);

        using var response = await client.PostAsync(new Uri("/signout", UriKind.Relative), new FormUrlEncodedContent([new("__RequestVerificationToken", token)]), Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await RevokedAsync());
        var url = new Uri(WebUtility.HtmlDecode(Refresh().Match(html).Groups["url"].Value));
        Assert.Equal(FakeIdp.Issuer + "/logout", url.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal(FakeIdp.ClientId, query["client_id"].ToString());
        Assert.Equal("http://localhost/signed-out", query["post_logout_redirect_uri"].ToString());
        Assert.Equal(3, query["id_token_hint"].ToString().Split('.').Length);
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "signout.oidc-provider", Ct)));

        using var back = await _test.Client().GetAsync(new Uri("/signed-out", UriKind.Relative), Ct);
        Assert.Equal("/signin", back.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Without_sign_out_at_the_provider_signing_out_stays_at_homeport()
    {
        _test.Idp.Discovery["end_session_endpoint"] = FakeIdp.Issuer + "/logout";
        var client = await SignedInAsync();
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var token = WebUtility.HtmlDecode(TokenInput().Match(home).Groups["value"].Value);

        using var response = await client.PostAsync(new Uri("/signout", UriKind.Relative), new FormUrlEncodedContent([new("__RequestVerificationToken", token)]), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);
        Assert.Null((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).IdTokenHint);
    }

    [Fact]
    public async Task A_long_sid_ends_only_its_own_session_even_when_another_shares_its_first_200_characters()
    {
        var start = new string('s', 200);
        await _test.ConfigureAsync(provider: p => p.BackChannelLogout = true);
        foreach (var sid in new[] { start + "-one", start + "-two" })
        {
            _test.Idp.Claims["sid"] = sid;
            using var client = _test.Client();
            using var signedIn = await _test.SignInAsync(client);
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        }

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = start + "-two" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sessions = await _test.WithDbAsync(db => db.Sessions.ToListAsync(Ct));
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, s => Assert.StartsWith("sha256:", s.ProviderSid, StringComparison.Ordinal));
        Assert.Single(sessions, s => s.Revoked);
    }

    [Theory]
    [InlineData(250)]
    [InlineData(200)]
    [InlineData(0)]
    public async Task A_session_from_before_sids_were_hashed_still_ends_by_its_sid(int length)
    {
        // Before, a sid was kept as it was, cut at 200 characters, even one that starts like a hashed one.
        var sid = length == 0 ? "sha256:legacy-session" : new string('t', length);
        await SignedInAsync(p => p.BackChannelLogout = true);
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ProviderSid, OidcSessionInfo.Cut(sid)), Ct));

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = sid }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await RevokedAsync());
    }

    [Fact]
    public async Task A_new_session_whose_sid_is_the_start_of_a_longer_one_isnt_ended_with_it()
    {
        var shorter = new string('v', 200);
        await SignedInAsync(p => p.BackChannelLogout = true);
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ProviderSid, OidcSessionInfo.StoredSid(shorter)), Ct));

        using var response = await PostLogoutAsync(_test.Idp.LogoutToken(new() { ["sid"] = shorter + "-longer" }));

        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(s => s.Revoked, Ct)));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(0)]
    public void A_logout_noted_before_the_session_exists_is_found_by_the_sid_the_sign_in_stores(int length)
    {
        var sid = length == 0 ? "sha256:not-really-a-hash" : new string('u', length);
        var logouts = new OidcRecentLogouts(TimeProvider.System);

        logouts.Note("keycloak", sid, signed: true);

        Assert.True(logouts.Has("keycloak", OidcSessionInfo.StoredSid(sid)));
        Assert.False(logouts.Has("keycloak", OidcSessionInfo.StoredSid(sid + "x")));
    }

    // Alice signs in with the fake provider, which names its session sid-1.
    private async Task<HttpClient> SignedInAsync(Action<OidcProviderSettings>? provider = null)
    {
        await _test.ConfigureAsync(provider: provider);
        _test.Idp.Claims["sid"] = "sid-1";
        var client = _test.Client();
        using var response = await _test.SignInAsync(client);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("http://localhost/", response.Headers.Location!.ToString());
        return client;
    }

    private async Task<HttpResponseMessage> PostLogoutAsync(string logoutToken)
    {
        using var client = _test.Client();
        return await client.PostAsync(new Uri(BackChannel, UriKind.Relative), new FormUrlEncodedContent([new("logout_token", logoutToken)]), Ct);
    }

    private Task<bool> RevokedAsync() => _test.WithDbAsync(db => db.Sessions.AllAsync(s => s.Revoked, Ct));

    [GeneratedRegex("""<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex TokenInput();

    [GeneratedRegex("""<meta http-equiv="refresh" content="0;url=(?<url>[^"]+)" />""")]
    private static partial Regex Refresh();
}
