using System.Net;
using System.Security.Claims;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HomePort.Tests;

/// <summary>HomePort with a shared cookie domain and an https public URL, as the owner runs it, for <see cref="SessionCookieTests"/>.</summary>
public sealed class SharedDomainFixture : IDisposable
{
    public const string PortalHost = "portal.example.test";

    public HomePortFactory Factory { get; } = new()
    {
        Settings = [("HomePort:CookieDomain", ".example.test"), ("HomePort:PublicUrl", $"https://{PortalHost}")],
    };

    public void Dispose() => Factory.Dispose();
}

/// <summary>The host-only session cookie, the move from the old shared one, the narrowed Organizr cookie and the isolation headers.</summary>
public sealed class SessionCookieTests(SharedDomainFixture fixture) : IClassFixture<SharedDomainFixture>
{
    private const string Password = "Correct-horse-1";
    private static readonly Uri Portal = new($"https://{SharedDomainFixture.PortalHost}");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Theory]
    [InlineData("https://portal.example.test", "__Host-homeport_session", true)]
    [InlineData("http://portal.example.test", "__Host-homeport_session", true)]
    [InlineData("http://192.168.0.5:8090", "homeport_session", false)]
    public async Task The_session_cookie_is_host_only_whatever_the_cookie_domain(string address, string name, bool secure)
    {
        var user = await Factory.AddUserAsync($"host-only-{secure}-{address.Length}", GroupLevels.User);

        using var response = await Client(new Uri(address)).GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);

        var cookie = Assert.Single(SigninFixture.SetCookies(response), c => c.Contains("homeport_session", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith(name + "=", cookie, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/;", cookie + ";", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(secure, cookie.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_old_shared_cookie_is_moved_to_the_host_only_name_once_without_signing_out()
    {
        var user = await Factory.AddUserAsync("migrating", GroupLevels.User);
        var current = await SignInAsync(user);
        var old = Reprotect(current, ticket => ticket.Properties.Items.Remove(SessionCookie.HostOnlyMarker));

        using var moved = await SendAsync("/api/v2/token/me", $"{SessionCookie.LegacyName}={old}");
        var cookies = SigninFixture.SetCookies(moved).ToList();
        var reissued = Value(Assert.Single(cookies, c => c.StartsWith(SessionCookie.SecureName + "=", StringComparison.Ordinal)));
        using var after = await SendAsync("/api/v2/token/me", $"{SessionCookie.SecureName}={reissued}");
        // Until then, the nginx gate on an app's host still sees the old copy on the shared domain.
        using var gate = await SendAsync("/api/v2/auth/998", $"{SessionCookie.LegacyName}={old}");

        Assert.True(await SignedInAsync(moved));
        Assert.Equal(SessionId(old), SessionId(reissued));
        Assert.Contains(cookies, c => IsExpired(c, SessionCookie.LegacyName) && c.Contains("domain=.example.test", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(cookies, c => IsExpired(c, SessionCookie.LegacyName) && !c.Contains("domain=", StringComparison.OrdinalIgnoreCase));
        Assert.True(await SignedInAsync(after));
        Assert.DoesNotContain(SigninFixture.SetCookies(after), c => c.Contains("homeport_session", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(HttpStatusCode.OK, gate.StatusCode);
    }

    [Fact]
    public async Task An_old_ticket_behind_the_lock_screen_is_never_renewed_unmarked()
    {
        var user = await Factory.AddUserAsync("locked-old", GroupLevels.User);
        var current = await SignInAsync(user);
        var sessionId = SessionId(current);
        // An older version's ticket past half its idle time, which sliding expiration would renew.
        var old = Reprotect(current, ticket =>
        {
            ticket.Properties.Items.Remove(SessionCookie.HostOnlyMarker);
            ticket.Properties.IssuedUtc = DateTimeOffset.UtcNow.AddDays(-5);
            ticket.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddDays(2);
        });
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, true), Cancel));

        using var locked = await SendAsync("/api/v2/token/me", $"{SessionCookie.LegacyName}={old}");

        Assert.False(await SignedInAsync(locked));
        Assert.DoesNotContain(SigninFixture.SetCookies(locked), c => c.StartsWith(SessionCookie.SecureName + "=", StringComparison.Ordinal) && !c.StartsWith(SessionCookie.SecureName + "=;", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData(Web.Tabs.TabsEndpoints.HealthPath, false)]
    [InlineData("/API/Tabs/Health", false)]
    public async Task The_question_about_the_up_down_dots_never_renews_a_session(string path, bool renews)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        var properties = new AuthenticationProperties { Items = { [SessionCookie.HostOnlyMarker] = "1" } };
        var context = new CookieSlidingExpirationContext(http, new AuthenticationScheme("test", null, typeof(CookieAuthenticationHandler)),
            new CookieAuthenticationOptions(), new AuthenticationTicket(new ClaimsPrincipal(), properties, "test"), TimeSpan.FromDays(5), TimeSpan.FromDays(2))
        {
            ShouldRenew = true,
        };

        await SessionCookie.CheckSlidingAsync(context);

        Assert.Equal(renews, context.ShouldRenew);
    }

    [Fact]
    public async Task A_current_ticket_under_the_old_name_over_https_is_refused_and_expired()
    {
        var user = await Factory.AddUserAsync("planted", GroupLevels.User);
        var current = await SignInAsync(user);

        using var planted = await SendAsync("/api/v2/token/me", $"{SessionCookie.LegacyName}={current}");
        using var miscased = await SendAsync("/api/v2/token/me", $"__HOST-homeport_session={current}");

        Assert.False(await SignedInAsync(planted));
        Assert.Contains(SigninFixture.SetCookies(planted), c => IsExpired(c, SessionCookie.LegacyName) && c.Contains("domain=.example.test", StringComparison.OrdinalIgnoreCase));
        Assert.False(await SignedInAsync(miscased));
    }

    [Theory]
    [InlineData("__Host-homeport_session={value}; __HOST-homeport_session=planted")]
    [InlineData("__host-homeport_session=planted; __Host-homeport_session={value}")]
    [InlineData("__HOST-homeport_session=chunks-2; __Host-homeport_session={value}")]
    public async Task A_planted_copy_in_another_case_never_locks_out_the_real_cookie(string cookie)
    {
        var user = await Factory.AddUserAsync("case-copy-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        var current = await SignInAsync(user);

        using var response = await SendAsync("/api/v2/token/me", cookie.Replace("{value}", current, StringComparison.Ordinal));

        Assert.True(await SignedInAsync(response));
    }

    [Fact]
    public async Task With_a_cookie_domain_the_organizr_cookie_only_counts_for_forward_auth()
    {
        await AddPasswordUserAsync("narrowed");
        var (name, token) = await CompatLoginAsync("narrowed");

        using var page = await SendAsync("/api/v2/token/me", $"{name}={token}");
        using var account = await SendAsync("/account", $"{name}={token}");
        using var compatGate = await SendAsync("/api/v2/auth/998", $"{name}={token}");
        using var nativeGate = await SendAsync("/auth/check?group=998", $"{name}={token}");

        Assert.False(await SignedInAsync(page));
        Assert.Equal(HttpStatusCode.Redirect, account.StatusCode);
        Assert.Equal(HttpStatusCode.OK, compatGate.StatusCode);
        Assert.Equal("narrowed", compatGate.Headers.GetValues("X-Organizr-User").Single());
        Assert.Equal(HttpStatusCode.OK, nativeGate.StatusCode);
        // Still a valid cookie: a guest answer here must not delete it.
        Assert.DoesNotContain(SigninFixture.SetCookies(page), c => c.StartsWith(name + "=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Turned_off_the_organizr_cookie_signs_in_everywhere_again()
    {
        await AddPasswordUserAsync("widened");
        var (name, token) = await CompatLoginAsync("widened");
        await SaveSigninAsync(settings => settings.OrganizrCookieForwardAuthOnly = false);
        try
        {
            using var page = await SendAsync("/api/v2/token/me", $"{name}={token}");
            Assert.True(await SignedInAsync(page));
        }
        finally
        {
            await SaveSigninAsync(settings => settings.OrganizrCookieForwardAuthOnly = null);
        }
    }

    [Fact]
    public async Task The_organizr_cookie_is_shared_by_default_and_host_only_when_asked()
    {
        await AddPasswordUserAsync("shared-copy");
        await AddPasswordUserAsync("host-copy");

        using var shared = await CompatLoginResponseAsync("shared-copy");
        await SaveSigninAsync(settings => settings.OrganizrCookieHostOnly = true);
        try
        {
            using var hostOnly = await CompatLoginResponseAsync("host-copy");
            var copies = SigninFixture.SetCookies(hostOnly).Where(c => c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal)).ToList();
            Assert.DoesNotContain("domain=", Assert.Single(copies), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await SaveSigninAsync(settings => settings.OrganizrCookieHostOnly = false);
        }

        Assert.Contains(SigninFixture.SetCookies(shared), c => c.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal) && c.Contains("domain=.example.test", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null, ".example.test", true)]
    [InlineData(null, null, false)]
    [InlineData(false, ".example.test", false)]
    [InlineData(true, null, true)]
    public void The_forward_auth_only_default_follows_the_cookie_domain(bool? setting, string? cookieDomain, bool expected)
    {
        var settings = new SigninSettings { OrganizrCookieForwardAuthOnly = setting };

        Assert.Equal(expected, settings.OrganizrCookieOnlyForForwardAuth(new HomePortOptions { CookieDomain = cookieDomain }));
        Assert.False(settings.OrganizrCookieHostOnly);
    }

    [Fact]
    public async Task HomePorts_responses_carry_the_isolation_headers()
    {
        using var client = Client(Portal);
        using var signin = await client.GetAsync(new Uri("/signin", UriKind.Relative), Cancel);
        using var icon = await client.GetAsync(new Uri("/icons/tab.svg", UriKind.Relative), Cancel);
        using var portal = await client.GetAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Equal("?1", Header(signin, "Origin-Agent-Cluster"));
        Assert.Equal("same-origin", Header(signin, "Cross-Origin-Opener-Policy"));
        Assert.Equal("same-origin", Header(signin, "Cross-Origin-Resource-Policy"));
        Assert.Equal("require-trusted-types-for 'script'", Header(signin, "Content-Security-Policy-Report-Only"));
        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        // Pictures custom HTML blocks (opaque origins) and gated apps' pages show.
        Assert.Equal("cross-origin", Header(icon, "Cross-Origin-Resource-Policy"));
        Assert.Equal("?1", Header(icon, "Origin-Agent-Cluster"));
        // The tab shell lets framed apps keep their sign-in popups.
        Assert.Equal("same-origin-allow-popups", Header(portal, "Cross-Origin-Opener-Policy"));
    }

    private HttpClient Client(Uri address) =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = address, AllowAutoRedirect = false, HandleCookies = false });

    private async Task<HttpResponseMessage> SendAsync(string path, string cookie)
    {
        using var client = Client(Portal);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request, Cancel);
    }

    /// <summary>A fresh session's <c>__Host-homeport_session</c> value.</summary>
    private async Task<string> SignInAsync(User user)
    {
        using var response = await Client(Portal).GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        response.EnsureSuccessStatusCode();
        return Value(SigninFixture.SetCookies(response).Single(c => c.StartsWith(SessionCookie.SecureName + "=", StringComparison.Ordinal)));
    }

    private async Task AddPasswordUserAsync(string username) =>
        await Factory.UpdateAsync(async db =>
        {
            var user = new User { Username = username, GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            user.PasswordHash = LocalPasswords.Hash(user, Password);
            db.Users.Add(user);
            await db.SaveChangesAsync(Cancel);
        });

    private async Task<HttpResponseMessage> CompatLoginResponseAsync(string username)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/login", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent([new("username", username), new("password", Password)]),
        };
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, SigninFixture.NewIp());
        var response = await Client(Portal).SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    private async Task<(string Name, string Value)> CompatLoginAsync(string username)
    {
        using var response = await CompatLoginResponseAsync(username);
        return SigninFixture.FindCookie(response, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");
    }

    private async Task SaveSigninAsync(Action<SigninSettings> change)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<SigninSettings>(SigninSettings.Section, Cancel);
        change(settings);
        await store.SaveAsync(SigninSettings.Section, settings);
    }

    private static async Task<bool> SignedInAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        return json.RootElement.GetProperty("response").GetProperty("data").GetProperty("loggedin").GetBoolean();
    }

    private CookieAuthenticationOptions CookieOptions =>
        Factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(AuthSetup.Scheme);

    // An older version's ticket: the same session, without what this version adds.
    private string Reprotect(string value, Action<AuthenticationTicket> change)
    {
        var ticket = CookieOptions.TicketDataFormat.Unprotect(value) ?? throw new InvalidOperationException("Unreadable ticket");
        change(ticket);
        return CookieOptions.TicketDataFormat.Protect(ticket);
    }

    private string? SessionId(string value) =>
        CookieOptions.TicketDataFormat.Unprotect(value)?.Principal.FindFirstValue(HomePortClaims.SessionId);

    private static string Value(string setCookie) => setCookie.Split(';')[0].Split('=', 2)[1];

    private static bool IsExpired(string setCookie, string name) =>
        setCookie.StartsWith(name + "=;", StringComparison.Ordinal) && setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(", ", values) : null;
}
