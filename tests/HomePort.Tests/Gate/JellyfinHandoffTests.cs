using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Tests.Sso;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>
/// Jellyfin behind the built-in gate: the token goes to Jellyfin's host only, never to the parent domain (docs/sso.md).
/// HomePort at portal.example.test with the cookie domain .example.test, Jellyfin's public address gated.
/// </summary>
public sealed class JellyfinHandoffFixture : IAsyncLifetime
{
    public const string PortalHost = "portal.example.test";
    public const string JellyfinHost = "jellyfin.example.test";
    public const string OtherHost = "sonarr.example.test";

    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    internal FakeApp Jellyfin { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", $"https://{PortalHost}"), ("HomePort:CookieDomain", ".example.test")],
            ConfigureServices = services => SsoFixture.Route(services, SsoHttp.Jellyfin, Jellyfin),
        };
        var tokens = 0;
        Jellyfin.On("POST /Users/AuthenticateByName", _ => FakeApp.Json(
            $$"""{"User":{"Id":"u-alice","Name":"alice"},"AccessToken":"token-{{Interlocked.Increment(ref tokens)}}","ServerId":"server-1"}"""));
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
            await settings.SaveAsync(JellyfinSsoSettings.Section, new JellyfinSsoSettings { Enabled = true, Url = "http://jellyfin.test:8096", PublicUrl = $"https://{JellyfinHost}/" });
            db.GatedApps.AddRange(
                new GatedApp { Host = JellyfinHost, BackendUrl = Backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.AnySignedIn },
                new GatedApp { Host = OtherHost, BackendUrl = Backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.AnySignedIn });
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public sealed class JellyfinHandoffTests(JellyfinHandoffFixture fixture) : IClassFixture<JellyfinHandoffFixture>
{
    private const string AliceCredentials = """{"Servers":[{"ManualAddress":"https://jellyfin.example.test","Id":"server-1","UserId":"u-alice","AccessToken":"token-""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sign_in_keeps_the_token_off_the_parent_domain_and_the_gate_gives_it_to_jellyfins_host_only()
    {
        var (session, handoff, signIn) = await SignInAsync();

        // The sign-in itself sets no readable Jellyfin cookie anywhere, only the encrypted, HttpOnly hand-off.
        Assert.DoesNotContain(signIn, c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal));
        var handoffs = signIn.Where(c => c.StartsWith(JellyfinHandoff.Cookie + "=", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(handoffs);
        Assert.All(handoffs, c => Assert.Contains("httponly", c, StringComparison.Ordinal));
        Assert.DoesNotContain("token-", Uri.UnescapeDataString(handoff), StringComparison.Ordinal);

        using var first = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{session}; {JellyfinHandoff.Cookie}={handoff}; app=1");
        var set = SigninFixture.SetCookies(first).Where(c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal)).ToList();
        var readable = Assert.Single(set, c => !IsDeletion(c));
        Assert.StartsWith(AliceCredentials, Uri.UnescapeDataString(ValueOf(readable)), StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", readable, StringComparison.Ordinal);
        Assert.DoesNotContain("httponly", readable, StringComparison.Ordinal);
        Assert.Contains("samesite=lax", readable, StringComparison.Ordinal);
        Assert.Contains("secure", readable, StringComparison.Ordinal);
        // A parent-domain copy from before would shadow it, so it goes.
        Assert.Contains(set, c => IsDeletion(c) && c.Contains("domain=.example.test", StringComparison.Ordinal));
        // The hand-off is HomePort's: never forwarded to the app.
        Assert.Equal("app=1", EchoCookie(await EchoAsync(first)));

        // Once the browser holds exactly that cookie, nothing more is sent.
        using var again = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{session}; {JellyfinHandoff.Cookie}={handoff}; {JellyfinSso.CredentialsCookie}={ValueOf(readable)}");
        Assert.DoesNotContain(SigninFixture.SetCookies(again), c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal));

        // Another gated host never gets the token.
        using var other = await SendAsync(JellyfinHandoffFixture.OtherHost, $"{session}; {JellyfinHandoff.Cookie}={handoff}");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Empty(SigninFixture.SetCookies(other));
    }

    [Fact]
    public async Task Jellyfins_host_drops_the_readable_cookie_once_the_hand_off_isnt_for_this_session()
    {
        var (_, staleHandoff, _) = await SignInAsync();
        var (session, _, _) = await SignInAsync();
        const string Readable = $"{JellyfinSso.CredentialsCookie}=%7B%22Servers%22%3A%5B%5D%7D";

        // The browser now has someone else's (or an ended session's) hand-off, or none at all.
        using var mismatched = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{session}; {JellyfinHandoff.Cookie}={staleHandoff}; {Readable}");
        using var without = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{session}; {Readable}");
        using var forged = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{session}; {JellyfinHandoff.Cookie}=not-protected; {Readable}");

        foreach (var response in new[] { mismatched, without, forged })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var set = SigninFixture.SetCookies(response).Where(c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, set.Count);
            Assert.All(set, c => Assert.True(IsDeletion(c), c));
            Assert.Contains(set, c => !c.Contains("domain=", StringComparison.Ordinal));
            Assert.Contains(set, c => c.Contains("domain=.example.test", StringComparison.Ordinal));
        }

        // Other hosts only delete a host-only copy (one an earlier hand-off left); a parent-domain one isn't theirs.
        using var other = await SendAsync(JellyfinHandoffFixture.OtherHost, $"{session}; {Readable}");
        var deleted = Assert.Single(SigninFixture.SetCookies(other));
        Assert.True(IsDeletion(deleted), deleted);
        Assert.DoesNotContain("domain=", deleted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_jellyfin_moves_the_next_person_in_the_browser_never_gets_the_previous_persons_token_on_the_old_host()
    {
        try
        {
            // Person one signs in while Jellyfin is at A, and A hands them their host-only cookie.
            var (firstSession, firstHandoff, _) = await SignInAsync();
            using var atA = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{firstSession}; {JellyfinHandoff.Cookie}={firstHandoff}");
            var firstToken = ValueOf(Assert.Single(SigninFixture.SetCookies(atA), c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal) && !IsDeletion(c)));

            // An admin moves Jellyfin to B; A stays gated. Person two signs in in the same browser: their hand-off names B.
            await SaveJellyfinAsync(enabled: true, host: JellyfinHandoffFixture.OtherHost);
            var (secondSession, secondHandoff, _) = await SignInAsync();

            // The browser still holds person one's cookie for A. A must neither pass it to its app nor keep it.
            using var response = await SendAsync(JellyfinHandoffFixture.JellyfinHost,
                $"{secondSession}; {JellyfinHandoff.Cookie}={secondHandoff}; {JellyfinSso.CredentialsCookie}={firstToken}");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain(JellyfinSso.CredentialsCookie, EchoCookie(await EchoAsync(response)) ?? string.Empty, StringComparison.Ordinal);
            var set = SigninFixture.SetCookies(response).Where(c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(set);
            Assert.All(set, c => Assert.True(IsDeletion(c), c));
            Assert.Contains(set, c => !c.Contains("domain=", StringComparison.Ordinal));
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Fact]
    public async Task Turning_jellyfin_sso_off_takes_the_readable_cookie_back_even_from_a_valid_hand_off()
    {
        var (session, handoff, _) = await SignInAsync();
        await SaveJellyfinAsync(enabled: false);
        try
        {
            using var response = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{session}; {JellyfinHandoff.Cookie}={handoff}; {JellyfinSso.CredentialsCookie}=x");

            var set = SigninFixture.SetCookies(response).Where(c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(set);
            Assert.All(set, c => Assert.True(IsDeletion(c), c));
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Fact]
    public async Task Turning_jellyfin_sso_off_through_the_config_api_reloads_the_gate()
    {
        var config = fixture.Factory.Services.GetRequiredService<GateConfig>();
        var user = await fixture.Factory.AddUserAsync(CompatCalls.Unique("jfadmin"), GroupLevels.Admin);
        using var admin = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri($"https://{JellyfinHandoffFixture.PortalHost}") });
        using (var signIn = await admin.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct))
        {
            signIn.EnsureSuccessStatusCode();
        }

        try
        {
            (await CompatCalls.PutAsync(admin, "/api/v2/config", new { ssoJellyfin = false })).AssertSuccess("Config items updated");
            Assert.False(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.JellyfinHost))!.JellyfinSsoEnabled);

            (await CompatCalls.PutAsync(admin, "/api/v2/config", new { ssoJellyfin = true, jellyfinSSOURL = $"https://{JellyfinHandoffFixture.OtherHost}/" })).AssertSuccess("Config items updated");
            Assert.False(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.JellyfinHost))!.JellyfinHost);
            Assert.True(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.OtherHost))!.JellyfinHost);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }

        Assert.True(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.JellyfinHost))!.JellyfinSsoEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_denied_request_after_sign_out_still_takes_the_readable_cookie_back(bool browser)
    {
        var (session, handoff, _) = await SignInAsync();
        // Revoked, as signing out everywhere does it.
        await fixture.Factory.UpdateAsync(async db =>
        {
            await db.Sessions.ExecuteDeleteAsync(Ct);
            db.AccessChanged();
        });

        using var response = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{session}; {JellyfinHandoff.Cookie}={handoff}; {JellyfinSso.CredentialsCookie}=x", html: browser);

        Assert.Equal(browser ? HttpStatusCode.Redirect : HttpStatusCode.Unauthorized, response.StatusCode);
        var set = SigninFixture.SetCookies(response).Where(c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, set.Count);
        Assert.All(set, c => Assert.True(IsDeletion(c), c));
    }

    [Fact]
    public async Task A_sign_in_whose_settings_changed_meanwhile_never_puts_the_token_on_the_parent_domain()
    {
        // The settings this sign-in read before it waited for Jellyfin: SSO on, Jellyfin's (gated) host.
        var stale = new JellyfinSsoSettings { Enabled = true, Url = "http://jellyfin.test:8096", PublicUrl = $"https://{JellyfinHandoffFixture.JellyfinHost}/" };
        try
        {
            // Meanwhile an admin turned SSO off, then pointed it at another gated host: the gate reloaded each time.
            await SaveJellyfinAsync(enabled: false);
            Assert.StartsWith("skipped:", await SignInWithAsync(stale), StringComparison.Ordinal);
            await SaveJellyfinAsync(enabled: true, host: JellyfinHandoffFixture.OtherHost);
            Assert.StartsWith("skipped:", await SignInWithAsync(stale), StringComparison.Ordinal);
            // A gated host on a port the gate doesn't serve is still gated: no readable cookie either.
            Assert.StartsWith("skipped:", await SignInWithAsync(new JellyfinSsoSettings
            {
                Enabled = true, Url = "http://jellyfin.test:8096", PublicUrl = $"https://{JellyfinHandoffFixture.OtherHost}:8920/",
            }), StringComparison.Ordinal);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }

        async Task<string> SignInWithAsync(JellyfinSsoSettings settings)
        {
            await using var scope = fixture.Factory.Services.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Scheme = "https";
            http.Request.Host = new HostString(JellyfinHandoffFixture.PortalHost);
            var user = new User { Id = 9999, Username = "alice", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            var outcome = await JellyfinSso.SignInAsync(new SignInEvent(http, user, "password", "alice-password", new Dictionary<string, string>()), settings, Ct);

            // Nothing at all: no readable cookie, no hand-off.
            Assert.Equal(0, http.Response.Headers.SetCookie.Count);
            return outcome;
        }
    }

    private async Task SaveJellyfinAsync(bool enabled, string host = JellyfinHandoffFixture.JellyfinHost)
    {
        await fixture.Factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(JellyfinSsoSettings.Section,
            new JellyfinSsoSettings { Enabled = enabled, Url = "http://jellyfin.test:8096", PublicUrl = $"https://{host}/" }, Ct));
        await fixture.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
    }

    private async Task<(string Session, string Handoff, List<string> SetCookies)> SignInAsync()
    {
        var username = "alice-" + Guid.NewGuid().ToString("N")[..8];
        var user = new User { Username = username, GroupId = GroupLevels.User, Created = DateTime.UtcNow };
        user.PasswordHash = LocalPasswords.Hash(user, "alice-password");
        await fixture.Factory.UpdateAsync(async db =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });

        using var browser = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri($"https://{JellyfinHandoffFixture.PortalHost}") });
        using var response = await SigninFixture.CompatLoginAsync(browser, SigninFixture.NewIp(), ("username", username), ("password", "alice-password"));
        response.EnsureSuccessStatusCode();
        var cookies = SigninFixture.SetCookies(response).ToList();
        var session = cookies.Select(c => c.Split(';')[0]).First(c => c.StartsWith(SessionCookie.SecureName + "=", StringComparison.Ordinal));
        var handoff = ValueOf(cookies.First(c => c.StartsWith(JellyfinHandoff.Cookie + "=", StringComparison.Ordinal)));
        return (session, handoff, cookies);
    }

    private async Task<HttpResponseMessage> SendAsync(string host, string cookie, bool html = false)
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/web/", UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (html)
        {
            request.Headers.TryAddWithoutValidation("Accept", "text/html");
        }
        return await client.SendAsync(request, Ct);
    }

    private static string ValueOf(string setCookie) => setCookie.Split(';')[0].Split('=', 2)[1];

    private static bool IsDeletion(string setCookie) => setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.Ordinal);

    private static async Task<JsonElement> EchoAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));

    private static string? EchoCookie(JsonElement echo) =>
        echo.GetProperty("headers").TryGetProperty("cookie", out var value) ? value.GetString() : null;
}
