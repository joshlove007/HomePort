using System.Net;
using HomePort.Data;
using HomePort.Tests.Oidc;
using HomePort.Web.Auth;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Plex;
using HomePort.Web.Sso.Seerr;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Sso;

public sealed class SsoSignInTests : IClassFixture<SsoFixture>
{
    private const string CredentialsJsonForAlice =
        """{"Servers":[{"ManualAddress":"https://jellyfin.example.test","Id":"server-1","UserId":"u-alice","AccessToken":"token-1"}]}""";

    private readonly SsoFixture _app;

    public SsoSignInTests(SsoFixture app) => _app = app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task EnableBothAsync(Action<SeerrSsoSettings>? seerr = null)
    {
        await _app.SaveAsync(new JellyfinSsoSettings { Enabled = true, Url = SsoFixture.JellyfinUrl, PublicUrl = SsoFixture.JellyfinPublicUrl });
        var settings = new SeerrSsoSettings { Enabled = true, Url = SsoFixture.SeerrUrl };
        seerr?.Invoke(settings);
        await _app.SaveAsync(settings);
    }

    private static List<string> CookiesNamed(IEnumerable<string> setCookies, string name) =>
        [.. setCookies.Where(c => c.StartsWith(name + "=", StringComparison.Ordinal))];

    private static string ValueOf(string setCookie) => setCookie.Split(';')[0].Split('=', 2)[1];

    private static DateTimeOffset ExpiresOf(string setCookie) =>
        DateTimeOffset.Parse(
            setCookie.Split(';').Select(p => p.Trim()).Single(p => p.StartsWith("expires=", StringComparison.Ordinal))["expires=".Length..],
            System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsDeletion(string setCookie) => setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.Ordinal);

    private static async Task<HttpResponseMessage> PasswordSignInAsync(HttpClient browser, string username, string password, string? ip = null) =>
        await SigninFixture.CompatLoginAsync(browser, ip ?? SigninFixture.NewIp(), ("username", username), ("password", password));

    [Fact]
    public async Task A_password_sign_in_hands_jellyfin_and_seerr_sessions_to_the_shared_cookie_domain()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        await _app.AddUserAsync("alice", "alice-password", email: "alice@example.test");
        using var browser = _app.Browser();
        var ip = SigninFixture.NewIp();

        using var response = await PasswordSignInAsync(browser, "alice", "alice-password", ip);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookies = SigninFixture.SetCookies(response).ToList();
        var credentials = CookiesNamed(setCookies, JellyfinSso.CredentialsCookie);
        Assert.Equal(2, credentials.Count);
        Assert.Contains(credentials, c => c.Contains("domain=.example.test;", StringComparison.Ordinal));
        Assert.Contains(credentials, c => c.Contains("domain=portal.example.test;", StringComparison.Ordinal));
        Assert.All(credentials, c =>
        {
            Assert.Contains("path=/", c, StringComparison.Ordinal);
            Assert.Contains("secure", c, StringComparison.Ordinal);
            Assert.Contains("samesite=none", c, StringComparison.Ordinal);
            Assert.DoesNotContain("httponly", c, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(CredentialsJsonForAlice, Uri.UnescapeDataString(ValueOf(c)));
        });

        var authenticate = _app.Jellyfin.Single("POST /Users/AuthenticateByName");
        Assert.Matches("""^MediaBrowser Client="HomePort", Device="HomePort", DeviceId="HomePort_[0-9a-f]{16}", Version="1.0"$""", authenticate.Header("Authorization"));
        Assert.Equal(ip, authenticate.Header("X-Forwarded-For"));
        Assert.False(_app.Jellyfin.Called("POST /QuickConnect/Initiate"));

        // Seerr uses Jellyfin (mediaServerType 2), so it gets the Jellyfin name and password.
        Assert.Contains("\"username\":\"alice\"", _app.Seerr.Single("POST /api/v1/auth/jellyfin").Body, StringComparison.Ordinal);
        var sessions = CookiesNamed(setCookies, SeerrSso.SessionCookie);
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, c =>
        {
            Assert.Equal("s:alice-session.sig/part", Uri.UnescapeDataString(ValueOf(c)));
            // Unlike Organizr: only Seerr's server reads it.
            Assert.Contains("httponly", c, StringComparison.Ordinal);
        });
        Assert.Contains(sessions, c => c.Contains("domain=.example.test;", StringComparison.Ordinal));

        // Not remembered: they end with the one-day HomePort session, not after rememberMeDays.
        Assert.All(credentials.Concat(sessions), c => Assert.InRange(ExpiresOf(c) - DateTimeOffset.UtcNow, TimeSpan.FromHours(23), TimeSpan.FromDays(1)));
        Assert.DoesNotContain(_app.Factory.Logs.Entries, e => e.Message.Contains("alice-password", StringComparison.Ordinal) || e.Message.Contains("token-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_single_sign_on_user_gets_jellyfin_and_seerr_through_quick_connect_for_their_trusted_name()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        // Not the HomePort username: only the name the identity provider vouches for picks the Jellyfin account.
        var user = new User { Id = 4242, Username = "someone-renamed", Email = "renamed@example.test" };

        var setCookies = await _app.WithScopeAsync(async services =>
        {
            var http = SsoFixture.HttpContextFor(services);
            var tokens = new Dictionary<string, string> { [JellyfinAccounts.TrustedUsernameKey] = "bob@example.test" };
            await SsoSignIn.SignedInAsync(new SignInEvent(http, user, "oidc:entra", null, tokens), Ct);
            return http.Response.Headers.SetCookie.Select(c => c!).ToList();
        });

        var initiate = _app.Jellyfin.Single("POST /QuickConnect/Initiate");
        Assert.DoesNotContain("Token=", initiate.Header("Authorization"), StringComparison.Ordinal);
        Assert.Equal("10.9.8.7", initiate.Header("X-Forwarded-For"));
        var approvals = _app.Jellyfin.Requests.Where(r => r.Route == "POST /QuickConnect/Authorize").ToList();
        Assert.Equal(["?code=123456&userId=u-bob", "?code=654321&userId=u-bob"], approvals.Select(a => a.Url.Query));
        Assert.All(approvals, a => Assert.Contains($"Token=\"{SsoFixture.ApiKey}\"", a.Header("Authorization"), StringComparison.Ordinal));
        Assert.Contains("jellyfin-qc-secret", _app.Jellyfin.Single("POST /Users/AuthenticateWithQuickConnect").Body, StringComparison.Ordinal);
        Assert.False(_app.Jellyfin.Called("POST /Users/AuthenticateByName"));

        var credentials = CookiesNamed(setCookies, JellyfinSso.CredentialsCookie);
        Assert.Equal(2, credentials.Count);
        Assert.Equal(
            """{"Servers":[{"ManualAddress":"https://jellyfin.example.test","Id":"server-1","UserId":"u-bob","AccessToken":"token-qc"}]}""",
            Uri.UnescapeDataString(ValueOf(credentials[0])));
        Assert.Equal("s:qc-session.sig", Uri.UnescapeDataString(ValueOf(CookiesNamed(setCookies, SeerrSso.SessionCookie)[0])));
        Assert.True(_app.Seerr.Called("POST /api/v1/auth/jellyfin/quickconnect/authenticate"));
    }

    [Fact]
    public async Task Quick_connect_on_jellyfin_10_8_is_logged_as_too_old_for_single_sign_on()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        // As Jellyfin 10.8.13 answers: it approves a code only for the account whose token calls, so never with the API key.
        _app.Jellyfin.On("POST /QuickConnect/Authorize", _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("Error processing request.", System.Text.Encoding.UTF8, "text/plain"),
        });
        _app.Jellyfin.On("GET /System/Info/Public", _ => FakeApp.Json("""{"ServerName":"media","Version":"10.8.13","ProductName":"Jellyfin Server","Id":"server-1"}"""));
        var user = new User { Id = 4244, Username = "bob", IdentifiersTrusted = true };

        var setCookies = await _app.WithScopeAsync(async services =>
        {
            var http = SsoFixture.HttpContextFor(services);
            await SsoSignIn.SignedInAsync(new SignInEvent(http, user, "oidc:entra", null, new Dictionary<string, string>()), Ct);
            return http.Response.Headers.SetCookie.Select(c => c!).ToList();
        });

        Assert.Empty(CookiesNamed(setCookies, JellyfinSso.CredentialsCookie));
        Assert.False(_app.Jellyfin.Called("POST /Users/AuthenticateWithQuickConnect"));
        var warnings = _app.Factory.Logs.Entries.Where(e => e.Category == typeof(SsoSignIn).FullName).Select(e => e.Message).ToList();
        // Jellyfin's own Quick Connect and Seerr's, which Jellyfin approves too.
        Assert.Equal(2, warnings.Count(m => m.Contains("Jellyfin 10.8.13 can't approve Quick Connect for another account", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_single_sign_on_user_without_trusted_names_gets_no_quick_connect()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        // "Bob" exists in Jellyfin, but this name was chosen by its owner, not confirmed by a directory, import or Admin.
        var user = new User { Id = 4243, Username = "Bob", IdentifiersTrusted = false };

        var setCookies = await _app.WithScopeAsync(async services =>
        {
            var http = SsoFixture.HttpContextFor(services);
            await SsoSignIn.SignedInAsync(new SignInEvent(http, user, "oidc:keycloak", null, new Dictionary<string, string>()), Ct);
            return http.Response.Headers.SetCookie.Select(c => c!).ToList();
        });

        Assert.Empty(setCookies);
        Assert.False(_app.Jellyfin.Called("POST /QuickConnect/Initiate"));
        Assert.False(_app.Jellyfin.Called("POST /QuickConnect/Authorize"));
        Assert.False(_app.Seerr.Called("POST /api/v1/auth/jellyfin/quickconnect/initiate"));
    }

    [Fact]
    public void Candidate_names_are_trusted_names_first_with_the_part_before_the_at_sign_only_for_usernames()
    {
        var user = new User { Username = "bob.h@corp.example", Email = "bob@mail.example", IdentifiersTrusted = true };
        var signIn = new SignInEvent(
            new DefaultHttpContext(), user, "oidc:entra", null,
            new Dictionary<string, string> { [JellyfinAccounts.TrustedUsernameKey] = "robert@corp.example", [JellyfinAccounts.TrustedEmailKey] = "robert@mail.example" });

        Assert.Equal(
            ["robert@corp.example", "robert", "bob.h@corp.example", "bob.h", "robert@mail.example", "bob@mail.example"],
            JellyfinAccounts.CandidateNames(signIn));

        user.IdentifiersTrusted = false;
        Assert.Equal(["robert@corp.example", "robert", "robert@mail.example"], JellyfinAccounts.CandidateNames(signIn));
    }

    [Fact]
    public async Task Nothing_is_set_or_called_while_both_features_are_off()
    {
        await _app.ResetAsync();
        await _app.AddUserAsync("dave", "dave-password");
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, "dave", "dave-password");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookies = SigninFixture.SetCookies(response).ToList();
        Assert.Empty(CookiesNamed(setCookies, JellyfinSso.CredentialsCookie));
        Assert.Empty(CookiesNamed(setCookies, SeerrSso.SessionCookie));
        Assert.Empty(_app.Jellyfin.Requests);
        Assert.Empty(_app.Seerr.Requests);
    }

    [Fact]
    public async Task Failures_are_logged_and_never_fail_the_sign_in()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        _app.Jellyfin.Down = true;
        _app.Seerr.On("POST /api/v1/auth/jellyfin", _ => FakeApp.Status(HttpStatusCode.Unauthorized));
        await _app.AddUserAsync("erin", "erin-password");
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, "erin", "erin-password");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookies = SigninFixture.SetCookies(response).ToList();
        Assert.NotEmpty(CookiesNamed(setCookies, SessionCookie.SecureName));
        Assert.Empty(CookiesNamed(setCookies, JellyfinSso.CredentialsCookie));
        Assert.Empty(CookiesNamed(setCookies, SeerrSso.SessionCookie));
        var warnings = _app.Factory.Logs.Entries.Where(e => e.Category == typeof(SsoSignIn).FullName).Select(e => e.Message).ToList();
        Assert.Contains(warnings, m => m.Contains("Jellyfin couldn't be reached (ConnectionError)", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.Contains("Seerr answered 401 to POST /api/v1/auth/jellyfin", StringComparison.Ordinal));
        Assert.DoesNotContain(_app.Factory.Logs.Entries, e => e.Message.Contains("erin-password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Seerr_falls_back_to_the_fallback_account_when_the_persons_own_sign_in_is_refused()
    {
        await _app.ResetAsync();
        await EnableBothAsync(seerr =>
        {
            seerr.AuthType = SeerrSsoSettings.AuthLocal;
            seerr.FallbackUser = "requests@example.test";
        });
        await _app.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(SeerrSsoSettings.FallbackPasswordSecret, "fallback-password", Ct);
            return true;
        });
        await _app.AddUserAsync("frank", "frank-password", email: "frank@example.test");
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, "frank", "frank-password");

        var attempts = _app.Seerr.Requests.Where(r => r.Route == "POST /api/v1/auth/local").Select(r => r.Body!).ToList();
        Assert.Equal(2, attempts.Count);
        Assert.Contains("\"email\":\"frank@example.test\"", attempts[0], StringComparison.Ordinal);
        Assert.Contains("\"email\":\"requests@example.test\"", attempts[1], StringComparison.Ordinal);
        Assert.False(_app.Seerr.Called("GET /api/v1/settings/public"));
        var session = Assert.Single(CookiesNamed(SigninFixture.SetCookies(response), SeerrSso.SessionCookie), c => c.Contains("domain=.example.test;", StringComparison.Ordinal));
        Assert.Equal("s:fallback-session.sig", Uri.UnescapeDataString(ValueOf(session)));
    }

    [Fact]
    public async Task Signing_out_deletes_the_cookies_on_the_cookie_domain_and_the_host()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        await _app.AddUserAsync("gina", "alice-password");
        _app.Jellyfin.On("POST /Users/AuthenticateByName", _ => FakeApp.Json("""{"User":{"Id":"u-gina"},"AccessToken":"token-gina","ServerId":"server-1"}"""));
        using var browser = _app.Browser();
        using (var signIn = await PasswordSignInAsync(browser, "gina", "alice-password"))
        {
            Assert.Equal(2, CookiesNamed(SigninFixture.SetCookies(signIn), JellyfinSso.CredentialsCookie).Count);
        }

        using var signOut = await browser.GetAsync(new Uri("/test/signout", UriKind.Relative), Ct);

        var setCookies = SigninFixture.SetCookies(signOut).ToList();
        foreach (var name in new[] { JellyfinSso.CredentialsCookie, SeerrSso.SessionCookie })
        {
            var deletions = CookiesNamed(setCookies, name);
            Assert.Equal(2, deletions.Count);
            Assert.All(deletions, c => Assert.StartsWith($"{name}=; expires=Thu, 01 Jan 1970", c, StringComparison.Ordinal));
            Assert.Contains(deletions, c => c.Contains("domain=.example.test;", StringComparison.Ordinal));
            Assert.Contains(deletions, c => c.Contains("domain=portal.example.test;", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Without_a_cookie_domain_nothing_is_set_even_when_enabled()
    {
        var jellyfin = new FakeApp();
        using var factory = new HomePortFactory
        {
            ConfigureServices = services => SsoFixture.Route(services, SsoHttp.Jellyfin, jellyfin),
        };
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(
            JellyfinSsoSettings.Section, new JellyfinSsoSettings { Enabled = true, Url = SsoFixture.JellyfinUrl }, Ct);
        var http = SsoFixture.HttpContextFor(scope.ServiceProvider);

        await SsoSignIn.SignedInAsync(new SignInEvent(http, new User { Id = 1, Username = "alice" }, "local", "alice-password", new Dictionary<string, string>()), Ct);

        Assert.Equal(0, http.Response.Headers.SetCookie.Count);
        Assert.Empty(jellyfin.Requests);
    }

    [Fact]
    public async Task The_oidc_flow_passes_only_the_names_its_provider_vouches_for()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync();
        test.Idp.Claims["email_verified"] = true;
        using var client = test.Client();

        using var response = await test.SignInAsync(client);

        var signIn = Assert.Single(test.SignIns);
        Assert.Equal("alice", signIn.ProviderTokens[JellyfinAccounts.TrustedUsernameKey]);
        Assert.Equal("alice@example.test", signIn.ProviderTokens[JellyfinAccounts.TrustedEmailKey]);

        using var untrusted = new OidcTestApp();
        await untrusted.ConfigureAsync("generic");
        using var other = untrusted.Client();
        using var second = await untrusted.SignInAsync(other, "generic");
        var untrustedSignIn = Assert.Single(untrusted.SignIns);
        Assert.False(untrustedSignIn.ProviderTokens.ContainsKey(JellyfinAccounts.TrustedUsernameKey));
        Assert.False(untrustedSignIn.ProviderTokens.ContainsKey(JellyfinAccounts.TrustedEmailKey));
    }

    private void AcceptAnyJellyfinPassword(string userId) =>
        _app.Jellyfin.On("POST /Users/AuthenticateByName", _ => FakeApp.Json($$"""{"User":{"Id":"{{userId}}"},"AccessToken":"token-{{userId}}","ServerId":"server-1"}"""));

    private static async Task<List<string>> VisitAsync(HttpClient browser)
    {
        using var response = await browser.GetAsync(new Uri("/", UriKind.Relative), Ct);
        return [.. SigninFixture.SetCookies(response)];
    }

    [Fact]
    public async Task A_shared_cookie_lifetime_cuts_only_the_script_readable_jellyfin_cookie_short()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        await _app.SaveAsync(new JellyfinSsoSettings { Enabled = true, Url = SsoFixture.JellyfinUrl, PublicUrl = SsoFixture.JellyfinPublicUrl, CookieMinutes = 30 });
        AcceptAnyJellyfinPassword("u-shortcookie");
        await _app.AddUserAsync("shortcookie", "alice-password");
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, "shortcookie", "alice-password");

        var setCookies = SigninFixture.SetCookies(response).ToList();
        var credentials = CookiesNamed(setCookies, JellyfinSso.CredentialsCookie);
        Assert.Equal(2, credentials.Count);
        Assert.All(credentials, c => Assert.InRange(ExpiresOf(c) - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(30)));
        // Seerr's HttpOnly cookie keeps the session's lifetime.
        Assert.All(CookiesNamed(setCookies, SeerrSso.SessionCookie), c => Assert.InRange(ExpiresOf(c) - DateTimeOffset.UtcNow, TimeSpan.FromHours(23), TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task A_remembered_sign_in_keeps_the_cookies_as_long_as_its_session()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        AcceptAnyJellyfinPassword("u-ivy");
        await _app.AddUserAsync("ivy", "alice-password");
        using var browser = _app.Browser();

        using var response = await SigninFixture.CompatLoginAsync(
            browser, SigninFixture.NewIp(), ("username", "ivy"), ("password", "alice-password"), ("remember", "1"));

        var setCookies = SigninFixture.SetCookies(response).ToList();
        var cookies = CookiesNamed(setCookies, JellyfinSso.CredentialsCookie).Concat(CookiesNamed(setCookies, SeerrSso.SessionCookie)).ToList();
        Assert.Equal(4, cookies.Count);
        Assert.All(cookies, c => Assert.InRange(ExpiresOf(c) - DateTimeOffset.UtcNow, TimeSpan.FromDays(7) - TimeSpan.FromHours(1), TimeSpan.FromDays(7)));
    }

    [Fact]
    public async Task A_new_sign_in_deletes_the_previous_persons_cookies_even_when_its_own_sso_fails()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        AcceptAnyJellyfinPassword("u-jack");
        await _app.AddUserAsync("jack", "alice-password");
        await _app.AddUserAsync("kate", "kate-password");
        using var browser = _app.Browser();
        using (var first = await PasswordSignInAsync(browser, "jack", "alice-password"))
        {
            Assert.Equal(2, CookiesNamed(SigninFixture.SetCookies(first), SeerrSso.SessionCookie).Count);
        }

        // Jack's HomePort session is still valid, so only the sign-in itself can clear what he left behind.
        _app.Jellyfin.Down = true;
        using var second = await PasswordSignInAsync(browser, "kate", "kate-password");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var setCookies = SigninFixture.SetCookies(second).ToList();
        foreach (var name in new[] { JellyfinSso.CredentialsCookie, SeerrSso.SessionCookie })
        {
            var cookies = CookiesNamed(setCookies, name);
            Assert.Equal(2, cookies.Count);
            Assert.All(cookies, c => Assert.True(IsDeletion(c), c));
        }
    }

    [Fact]
    public async Task Cookies_are_deleted_from_a_browser_whose_session_ended_without_signing_out()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        AcceptAnyJellyfinPassword("u-liam");
        var user = await _app.AddUserAsync("liam", "alice-password");
        using var browser = _app.Browser();
        using (await PasswordSignInAsync(browser, "liam", "alice-password"))
        {
        }

        Assert.Empty(CookiesNamed(await VisitAsync(browser), JellyfinSso.CredentialsCookie));

        await _app.Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
        var setCookies = await VisitAsync(browser);

        foreach (var name in new[] { JellyfinSso.CredentialsCookie, SeerrSso.SessionCookie })
        {
            var deletions = CookiesNamed(setCookies, name);
            Assert.Equal(2, deletions.Count);
            Assert.All(deletions, c => Assert.True(IsDeletion(c), c));
            Assert.Contains(deletions, c => c.Contains("domain=.example.test;", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Cookies_are_deleted_even_when_the_ended_session_asks_for_a_protected_page()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        AcceptAnyJellyfinPassword("u-noah");
        var user = await _app.AddUserAsync("noah", "alice-password", GroupLevels.CoAdmin);
        using var browser = _app.Browser();
        using (await PasswordSignInAsync(browser, "noah", "alice-password"))
        {
        }

        await _app.Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
        // Authorization answers this one (a redirect to sign in) without running the endpoint.
        using var response = await browser.GetAsync(new Uri("/admin/sso/jellyfin", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var setCookies = SigninFixture.SetCookies(response).ToList();
        foreach (var name in new[] { JellyfinSso.CredentialsCookie, SeerrSso.SessionCookie })
        {
            var deletions = CookiesNamed(setCookies, name);
            Assert.Equal(2, deletions.Count);
            Assert.All(deletions, c => Assert.True(IsDeletion(c), c));
        }
    }

    [Theory]
    [InlineData(SeerrSsoSettings.AuthJellyfin, new[] { "POST /api/v1/auth/jellyfin", "GET /api/v1/status", "POST /api/v1/auth/jellyfin" })]
    [InlineData(SeerrSsoSettings.AuthAuto, new[] { "GET /api/v1/settings/public", "POST /api/v1/auth/jellyfin" })]
    public async Task Seerr_with_csrf_protection_gets_the_token_and_cookie_with_the_sign_in(string authType, string[] expectedCalls)
    {
        await _app.ResetAsync();
        await EnableBothAsync(seerr => seerr.AuthType = authType);
        _app.EnableSeerrCsrf();
        AcceptAnyJellyfinPassword($"u-olive-{authType}");
        await _app.AddUserAsync($"olive-{authType}", "alice-password");
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, $"olive-{authType}", "alice-password");

        Assert.Equal(expectedCalls, _app.Seerr.Requests.Select(r => r.Route));
        var signIn = _app.Seerr.Requests.Last();
        Assert.Equal("_csrf=csrf-secret%2Fabc", signIn.Header("Cookie"));
        Assert.Equal("csrf-token/xyz=", signIn.Header("X-XSRF-TOKEN"));
        Assert.Equal("s:alice-session.sig/part", Uri.UnescapeDataString(ValueOf(CookiesNamed(SigninFixture.SetCookies(response), SeerrSso.SessionCookie)[0])));
    }

    [Theory]
    [InlineData("paul-null", """{"mediaServerType":null}""")]
    [InlineData("paul-text", """{"mediaServerType":"x"}""")]
    public async Task An_unusable_media_server_type_means_local_sign_in(string username, string publicSettings)
    {
        await _app.ResetAsync();
        await EnableBothAsync(seerr => seerr.FallbackUser = "requests@example.test");
        _app.Seerr.On("GET /api/v1/settings/public", _ => FakeApp.Json(publicSettings));
        AcceptAnyJellyfinPassword("u-paul");
        await _app.AddUserAsync(username, "paul-password", email: "paul@example.test");
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, username, "paul-password");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"email\":\"paul@example.test\"", _app.Seerr.Requests.First(r => r.Route == "POST /api/v1/auth/local").Body, StringComparison.Ordinal);
        Assert.False(_app.Seerr.Called("POST /api/v1/auth/jellyfin"));
    }

    [Fact]
    public async Task A_jellyfin_step_that_throws_still_clears_the_old_seerr_cookie_and_tries_seerr()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        AcceptAnyJellyfinPassword("u-quinn");
        await _app.AddUserAsync("quinn", "alice-password");
        await _app.AddUserAsync("rosa", "alice-password");
        using var browser = _app.Browser();
        using (await PasswordSignInAsync(browser, "quinn", "alice-password"))
        {
        }

        _app.Jellyfin.Failure = new InvalidOperationException("synthetic bug");
        _app.Seerr.Requests.Clear();
        using var response = await PasswordSignInAsync(browser, "rosa", "alice-password");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookies = SigninFixture.SetCookies(response).ToList();
        Assert.All(CookiesNamed(setCookies, JellyfinSso.CredentialsCookie), c => Assert.True(IsDeletion(c), c));
        var sessions = CookiesNamed(setCookies, SeerrSso.SessionCookie);
        Assert.Equal(4, sessions.Count);
        Assert.All(sessions.Take(2), c => Assert.True(IsDeletion(c), c));
        Assert.All(sessions.Skip(2), c => Assert.Equal("s:alice-session.sig/part", Uri.UnescapeDataString(ValueOf(c))));
        Assert.True(_app.Seerr.Called("POST /api/v1/auth/jellyfin"));
        Assert.Contains(_app.Factory.Logs.Entries, e => e.Message.Contains("Single sign-on to Jellyfin for user", StringComparison.Ordinal) && e.Message.Contains("failed unexpectedly", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Turning_a_feature_off_deletes_only_its_cookie()
    {
        await _app.ResetAsync();
        await EnableBothAsync();
        AcceptAnyJellyfinPassword("u-mia");
        await _app.AddUserAsync("mia", "alice-password");
        using var browser = _app.Browser();
        using (await PasswordSignInAsync(browser, "mia", "alice-password"))
        {
        }

        await _app.SaveAsync(new JellyfinSsoSettings { Enabled = false, Url = SsoFixture.JellyfinUrl });
        var setCookies = await VisitAsync(browser);

        Assert.Equal(2, CookiesNamed(setCookies, JellyfinSso.CredentialsCookie).Count(IsDeletion));
        Assert.Empty(CookiesNamed(setCookies, SeerrSso.SessionCookie));
    }

    private const string SamsPlexToken = "plex-token-of-sam";

    // Seerr set up with Plex (publicSettings) whose Plex sign-in knows only Sam's token, as plex.tv would.
    private async Task<User> SeerrWithPlexAsync(string username, string publicSettings = """{"mediaServerType":1,"initialized":true}""", Action<SeerrSsoSettings>? seerr = null)
    {
        await _app.ResetAsync();
        var settings = new SeerrSsoSettings { Enabled = true, Url = SsoFixture.SeerrUrl };
        seerr?.Invoke(settings);
        await _app.SaveAsync(settings);
        _app.Seerr.On("GET /api/v1/settings/public", _ => FakeApp.Json(publicSettings));
        _app.Seerr.On("POST /api/v1/auth/plex", request => request.Body == $$"""{"authToken":"{{SamsPlexToken}}"}"""
            ? SsoFixture.SeerrSession("s%3Aplex-session.sig")
            : FakeApp.Status(HttpStatusCode.Forbidden));
        var user = await _app.AddUserAsync(username, "sam-password", email: $"{username}@example.test");
        await _app.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PlexSsoSettings.TokenSecretName(user.Id), SamsPlexToken, Ct);
            return true;
        });
        return user;
    }

    private Task<List<string>> SingleSignOnAsync(User user) => _app.WithScopeAsync(async services =>
    {
        var http = SsoFixture.HttpContextFor(services);
        await SsoSignIn.SignedInAsync(new SignInEvent(http, user, "oidc:entra", null, new Dictionary<string, string>()), Ct);
        return http.Response.Headers.SetCookie.Select(c => c!).ToList();
    });

    [Fact]
    public async Task A_linked_plex_account_signs_people_in_to_a_plex_seerr_however_they_signed_in()
    {
        var sam = await SeerrWithPlexAsync("sam");
        _app.EnableSeerrCsrf();
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, "sam", "sam-password");
        var byPassword = CookiesNamed(SigninFixture.SetCookies(response), SeerrSso.SessionCookie);
        var bySingleSignOn = CookiesNamed(await SingleSignOnAsync(sam), SeerrSso.SessionCookie);

        Assert.Equal(2, byPassword.Count);
        Assert.Equal(2, bySingleSignOn.Count);
        Assert.All(byPassword.Concat(bySingleSignOn), c =>
        {
            Assert.Equal("s:plex-session.sig", Uri.UnescapeDataString(ValueOf(c)));
            Assert.Contains("httponly", c, StringComparison.Ordinal);
        });
        var plexSignIns = _app.Seerr.Requests.Where(r => r.Route == "POST /api/v1/auth/plex").ToList();
        Assert.Equal(2, plexSignIns.Count);
        Assert.All(plexSignIns, r =>
        {
            Assert.Equal("_csrf=csrf-secret%2Fabc", r.Header("Cookie"));
            Assert.Equal("csrf-token/xyz=", r.Header("X-XSRF-TOKEN"));
        });
        Assert.False(_app.Seerr.Called("POST /api/v1/auth/local"));
        Assert.DoesNotContain(_app.Factory.Logs.Entries, e => e.Message.Contains(SamsPlexToken, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tom-setup", SeerrSsoSettings.AuthLocal, """{"mediaServerType":1,"initialized":false}""", "POST /api/v1/auth/local")]
    [InlineData("tom-unsaid", SeerrSsoSettings.AuthAuto, """{"mediaServerType":1}""", "POST /api/v1/auth/local")]
    [InlineData("tom-jellyfin", SeerrSsoSettings.AuthJellyfin, """{"mediaServerType":1,"initialized":true}""", "POST /api/v1/auth/jellyfin")]
    public async Task The_plex_token_only_goes_to_a_seerr_set_up_with_plex_and_signing_in_with_plex(string username, string authType, string publicSettings, string expected)
    {
        var tom = await SeerrWithPlexAsync(username, publicSettings, s => s.AuthType = authType);
        using var browser = _app.Browser();

        using var response = await PasswordSignInAsync(browser, username, "sam-password");
        var bySingleSignOn = await SingleSignOnAsync(tom);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(_app.Seerr.Called("POST /api/v1/auth/plex"));
        Assert.True(_app.Seerr.Called(expected));
        Assert.Empty(CookiesNamed(bySingleSignOn, SeerrSso.SessionCookie));
    }

    [Fact]
    public async Task A_plex_token_seerr_refuses_falls_back_to_the_fallback_account()
    {
        var uma = await SeerrWithPlexAsync("uma", seerr: s => s.FallbackUser = "requests@example.test");
        await _app.WithScopeAsync(async services =>
        {
            var secrets = services.GetRequiredService<SecretStore>();
            await secrets.SetAsync(SeerrSsoSettings.FallbackPasswordSecret, "fallback-password", Ct);
            // Revoked at plex.tv since it was linked.
            await secrets.SetAsync(PlexSsoSettings.TokenSecretName(uma.Id), "plex-token-revoked", Ct);
            return true;
        });

        var cookies = CookiesNamed(await SingleSignOnAsync(uma), SeerrSso.SessionCookie);

        Assert.True(_app.Seerr.Called("POST /api/v1/auth/plex"));
        Assert.Contains("\"email\":\"requests@example.test\"", _app.Seerr.Single("POST /api/v1/auth/local").Body, StringComparison.Ordinal);
        Assert.Equal("s:fallback-session.sig", Uri.UnescapeDataString(ValueOf(cookies[0])));
    }
}
