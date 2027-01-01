using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Dock;

/// <summary>The weaker-isolation rule (protocol §13.5): HomePort sign-ins that would reach the app need the admin's acceptance.</summary>
public sealed class DockCookieScopeTests : IClassFixture<DockCookieScopeTests.Fixture>
{
    private readonly Fixture _fixture;

    public DockCookieScopeTests(Fixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Fixture : IDisposable
    {
        public HomePortFactory Host { get; } = new() { Settings = [("HomePort:CookieDomain", ".example.test"), ("HomePort:AdditionalHosts:0", "alias.example.test")] };

        public void Dispose() => Host.Dispose();
    }

    private async Task<IReadOnlyList<ReachingCookie>> ReachingAsync(string host)
    {
        await using var scope = _fixture.Host.Services.CreateAsyncScope();
        return await DockSites.ReachingCookiesAsync(scope.ServiceProvider, host, Ct);
    }

    private async Task SetHostOnlyAsync(bool hostOnly, DateTime? since = null)
    {
        await using var scope = _fixture.Host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var signin = await store.GetAsync<SigninSettings>(SigninSettings.Section, Ct);
        signin.OrganizrCookieHostOnly = hostOnly;
        signin.OrganizrCookieHostOnlySince = since;
        await store.SaveAsync(SigninSettings.Section, signin, Ct);
    }

    [Fact]
    public async Task The_compat_sign_in_on_the_cookie_domain_reaches_an_app_under_it_but_the_session_doesnt()
    {
        await SetHostOnlyAsync(false);

        var cookies = await ReachingAsync("ship.example.test");

        var signIn = Assert.Single(cookies, c => c.SignIn);
        Assert.StartsWith("organizr_token_", signIn.Name, StringComparison.Ordinal);
        Assert.Empty(await ReachingAsync("ship.elsewhere.test"));
    }

    [Fact]
    public async Task Nothing_reaches_the_app_once_the_compat_cookie_is_host_only_and_older_sessions_ended()
    {
        var user = await _fixture.Host.AddUserAsync("dock-older-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User);
        using var client = await _fixture.Host.SignedInClientAsync(user);
        try
        {
            // Sessions from before the switch may still hold a copy on the cookie domain, and so may any session when
            // HomePort doesn't know when it was switched.
            await SetHostOnlyAsync(true, DateTime.UtcNow.AddMinutes(1));
            Assert.Contains(await ReachingAsync("ship.example.test"), c => c.SignIn);
            await SetHostOnlyAsync(true);
            Assert.Contains(await ReachingAsync("ship.example.test"), c => c.SignIn);

            // Switched before any session still running began: none of them got a shared copy.
            await SetHostOnlyAsync(true, DateTime.UtcNow.AddHours(-1));
            Assert.DoesNotContain(await ReachingAsync("ship.example.test"), c => c.SignIn);
        }
        finally
        {
            await SetHostOnlyAsync(false);
        }
    }

    [Fact]
    public async Task HomePorts_other_names_are_never_docked()
    {
        await using var scope = _fixture.Host.Services.CreateAsyncScope();
        var host = new Uri("https://homepage.example.test/");

        Assert.NotNull(await DockSites.RefusalAsync(scope.ServiceProvider, new Uri("https://ALIAS.example.test:8443/"), host, Ct));
        Assert.Null(await DockSites.RefusalAsync(scope.ServiceProvider, new Uri("https://ship.example.test/"), host, Ct));
    }

    [Fact]
    public async Task Pairing_needs_the_admins_acceptance_while_a_sign_in_reaches_the_app()
    {
        await SetHostOnlyAsync(false);
        var user = await _fixture.Host.AddUserAsync("dock-cookie-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.Admin);
        using var client = await _fixture.Host.SignedInClientAsync(user);
        string? session = null;
        await _fixture.Host.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        var admin = new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session);
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest, FakeDockApp.Origin, out _)!;
        var host = new Uri("https://homepage.example.test/");
        var tab = new Tab { Name = "Cookie scope", Image = "dashboard-icons::ship" };

        await using var scope = _fixture.Host.Services.CreateAsyncScope();
        var refused = await DockConnect.StartAsync(scope.ServiceProvider, admin, host, manifest, new DockRequest(["theme"], [], [], false), tab, Confirmed.Passed, Ct);
        var accepted = await DockConnect.StartAsync(scope.ServiceProvider, admin, host, manifest, new DockRequest(["theme"], [], [], true), tab, Confirmed.Passed, Ct);

        Assert.Null(refused.Url);
        Assert.NotNull(accepted.Url);
    }

    [Fact]
    public async Task Retirement_also_blocks_the_old_cookie_on_an_http_alias_when_the_public_url_is_https()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.test"), ("HomePort:AdditionalHosts:0", "alias.example.test")] };
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(SigninSettings.Section, new SigninSettings { RetireLegacySessionCookie = true }, Ct));
        await using var scope = factory.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("alias.example.test");
        http.Request.Headers.Cookie = "homeport_session=old";
        Assert.Null(new SessionCookieManager().GetRequestCookie(http, AuthSetup.CookieName));
    }

    [Fact]
    public async Task A_retired_http_alias_redirects_sign_in_to_the_public_https_address()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.test"), ("HomePort:AdditionalHosts:0", "alias.example.test")] };
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(SigninSettings.Section, new SigninSettings { RetireLegacySessionCookie = true }, Ct));
        using var client = factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://alias.example.test/signin?rd=%2Faccount");
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("https://portal.example.test/signin?rd=%2Faccount", response.Headers.Location!.AbsoluteUri);
        using var publicHost = new HttpRequestMessage(HttpMethod.Get, "http://portal.example.test/signin");
        using var fallback = await client.SendAsync(publicHost, Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, fallback.StatusCode);
    }

    [Theory]
    [InlineData("homepage.example.com", "ship.example.com", true)]
    [InlineData("homepage.example.co.uk", "ship.example.co.uk", true)]
    [InlineData("example.co.uk", "other.co.uk", false)]
    [InlineData("homepage.example.com", "ship.example.net", false)]
    [InlineData("192.168.1.10", "192.168.1.11", false)]
    [InlineData("localhost", "ship.example.com", false)]
    [InlineData("example-portal.duckdns.org", "example-ship.duckdns.org", false)]
    [InlineData("homepage.example.duckdns.org", "ship.example.duckdns.org", true)]
    public void Same_site_is_what_browsers_make_of_it(string a, string b, bool same) =>
        Assert.Equal(same, DockSites.SameSite(a, b));

    [Theory]
    [InlineData("https://homepage.example.com", "https://ship.example.com:8443", true)]
    [InlineData("http://homepage.example.com:8080", "http://ship.example.com", true)]
    [InlineData("http://homepage.example.com", "https://ship.example.com", false)]
    [InlineData("https://192.168.1.10", "https://192.168.1.10:8443", true)]
    [InlineData("https://[2001:db8::1]", "https://[2001:db8::1]:8443", true)]
    [InlineData("https://homepage.b\u00fccher.example", "https://ship.xn--bcher-kva.example", true)]
    public void The_scheme_counts_for_a_site_and_the_port_does_not(string a, string b, bool same) =>
        Assert.Equal(same, DockSites.SameSite(new Uri(a), new Uri(b)));
}
