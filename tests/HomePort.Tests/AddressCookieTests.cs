using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// The sign-in cookies while a move between http and https waits to be confirmed: each address keeps its own, and what
/// went over http opens nothing over https.
/// </summary>
public sealed class AddressCookieTests
{
    private const string Password = "Correct-horse-1";
    private const string Host = "portal.example.test";
    private const string Plain = "http://" + Host + ":8080";
    private const string Secure = "https://" + Host;
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Outcome
    {
        Confirmed,
        Undone,
        TimeRanOut,
    }

    [Theory]
    [InlineData(null, Outcome.Confirmed)]
    [InlineData(null, Outcome.Undone)]
    [InlineData(".example.test", Outcome.Confirmed)]
    [InlineData(".example.test", Outcome.Undone)]
    [InlineData(".example.test", Outcome.TimeRanOut)]
    public async Task Moving_to_https_on_the_same_host_keeps_both_addresses_usable_until_it_is_settled(string? cookieDomain, Outcome end)
    {
        using var factory = await FactoryAsync(Plain, cookieDomain);
        var browser = new Browser(factory);
        await browser.SignInAsync(Plain);
        var id = await SaveAsync(factory, Secure);

        // Refresh at the old address, also after looking at the new one, which has its own sign-in.
        Assert.True(await browser.SignedInAsync(Plain));
        Assert.False(await browser.SignedInAsync(Secure));
        Assert.True(await browser.SignedInAsync(Plain));
        await browser.SignInAsync(Secure);
        Assert.True(await browser.SignedInAsync(Secure));
        Assert.True(await browser.SignedInAsync(Plain));

        // Out and in again at the old address; the new one's session isn't touched.
        await browser.SignOutAsync(Plain);
        Assert.False(await browser.SignedInAsync(Plain));
        Assert.True(await browser.SignedInAsync(Secure));
        await browser.SignInAsync(Plain);
        Assert.True(await browser.SignedInAsync(Plain));
        await browser.SignOutAsync(Secure);
        Assert.False(await browser.SignedInAsync(Secure));
        Assert.True(await browser.SignedInAsync(Plain));
        Assert.True(await browser.PassesForwardAuthAsync(Plain));
        await browser.SignInAsync(Secure);
        var overHttp = browser.Sent(Plain);

        await EndAsync(factory, id, end);

        if (end == Outcome.Confirmed)
        {
            Assert.True(await browser.SignedInAsync(Secure));
            Assert.False(await browser.SignedInAsync(Plain));
            Assert.DoesNotContain(browser.Sent(Secure), c => c.Name == SessionCookie.LegacyName);
            // The Organizr-compatible cookie the session went without while the address was on trial.
            Assert.All(browser.Sent(Secure).Where(c => c.Name.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal)), c => Assert.True(c.Secure));
            Assert.Contains(browser.Sent(Secure), c => c.Name.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal));
            Assert.True(await browser.PassesForwardAuthAsync(Secure));

            // Nothing read on the network opens the https side, under either name.
            foreach (var stolen in overHttp)
            {
                foreach (var name in new[] { stolen.Name, SessionCookie.SecureName })
                {
                    var thief = new Browser(factory);
                    thief.Plant(name, stolen.Value);
                    Assert.False(await thief.SignedInAsync(Secure));
                    thief.Plant(name, stolen.Value);
                    Assert.False(await thief.PassesForwardAuthAsync(Secure));
                }
            }
        }
        else
        {
            Assert.True(await browser.SignedInAsync(Plain));
            // A visit to https doesn't sign the http address out, and signing in there again still sets every cookie.
            await browser.SignedInAsync(Secure);
            Assert.True(await browser.SignedInAsync(Plain));
            await browser.SignOutAsync(Plain);
            await browser.SignInAsync(Plain);
            Assert.True(await browser.SignedInAsync(Plain));
            Assert.True(await browser.PassesForwardAuthAsync(Plain));
        }
    }

    [Theory]
    [InlineData(Outcome.Confirmed, true)]
    [InlineData(Outcome.Undone, true)]
    [InlineData(Outcome.Undone, false)]
    public async Task Moving_to_http_on_the_same_host_keeps_the_https_session_until_it_is_settled(Outcome end, bool passesScheme)
    {
        using var factory = await FactoryAsync(Secure, ".example.test");
        // A proxy that doesn't say the browser used https: HomePort sees http, the browser doesn't.
        var browser = new Browser(factory) { PassesScheme = passesScheme };
        await browser.SignInAsync(Secure);
        var id = await SaveAsync(factory, Plain);

        Assert.True(await browser.SignedInAsync(Secure));
        Assert.False(await browser.SignedInAsync(Plain));
        await browser.SignInAsync(Plain);
        Assert.True(await browser.SignedInAsync(Plain));
        Assert.True(await browser.SignedInAsync(Secure));

        await EndAsync(factory, id, end);

        Assert.True(await browser.SignedInAsync(end == Outcome.Confirmed ? Plain : Secure));
    }

    [Fact]
    public async Task What_went_over_http_at_the_old_host_opens_nothing_after_a_move_to_https_on_another_host()
    {
        const string old = "http://old.example.test:8080";
        using var factory = await FactoryAsync(old, ".example.test");
        var browser = new Browser(factory);
        await browser.SignInAsync(old);
        Assert.True(await browser.PassesForwardAuthAsync(Secure));
        var id = await SaveAsync(factory, Secure);
        Assert.True(await browser.PassesForwardAuthAsync(old));
        var token = browser.Sent(old).First(c => c.Name.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal));

        await EndAsync(factory, id, Outcome.Confirmed);

        var thief = new Browser(factory);
        thief.Plant(token.Name, token.Value);
        Assert.False(await thief.PassesForwardAuthAsync(Secure));
        // A name HomePort only has inside the network (what a proxy that hides host and scheme makes of https) still counts.
        var inside = new Browser(factory);
        await inside.SignInAsync("http://homeport:8080");
        Assert.True(await inside.PassesForwardAuthAsync(Secure));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".example.test")]
    public async Task A_name_kept_for_the_home_network_gets_working_cookies_after_the_move_that_open_nothing_over_https(string? cookieDomain)
    {
        const string old = "http://nas.example.test:8080";
        using var factory = await FactoryAsync(old, cookieDomain);
        var before = new Browser(factory);
        await before.SignInAsync(old);
        var early = Compat(before.Sent(old));
        var id = await SaveAsync(factory, Secure, keepOldHost: true);
        ((ManualTimers)factory.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromMinutes(1));
        await EndAsync(factory, id, Outcome.Confirmed);
        ((ManualTimers)factory.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromSeconds(5));

        // From before the move: refused at both.
        Assert.False(await PassesAsync(early, old));
        Assert.False(await PassesAsync(early, Secure));

        // Signed in there since: works there, and only there.
        var home = new Browser(factory);
        await home.SignInAsync(old);
        Assert.True(await home.SignedInAsync(old));
        await OnlyAtTheOldNameAsync(home);

        // Still signed in there from before: the next page brings a new one, so nobody is sent round in circles.
        Assert.True(await before.SignedInAsync(old));
        await OnlyAtTheOldNameAsync(before);

        async Task OnlyAtTheOldNameAsync(Browser browser)
        {
            var token = Compat(browser.Sent(old));
            Assert.True(await PassesAsync(token, old));
            Assert.False(await PassesAsync(token, Secure));
            Assert.False(await PassesAsync(token, Secure, passesScheme: false));
            foreach (var cookie in browser.Sent(old))
            {
                foreach (var name in new[] { cookie.Name, SessionCookie.SecureName })
                {
                    var thief = new Browser(factory);
                    thief.Plant(name, cookie.Value);
                    Assert.False(await thief.SignedInAsync(Secure));
                }
            }
        }

        async Task<bool> PassesAsync(Browser.Cookie cookie, string address, bool passesScheme = true)
        {
            var other = new Browser(factory) { PassesScheme = passesScheme };
            other.Plant(cookie.Name, cookie.Value);
            return await other.PassesForwardAuthAsync(address);
        }
    }

    [Fact]
    public async Task An_undone_move_to_https_leaves_the_old_names_cookies_alone()
    {
        const string old = "http://nas.example.test:8080";
        using var factory = await FactoryAsync(old, null);
        var browser = new Browser(factory);
        await browser.SignInAsync(old);
        await EndAsync(factory, await SaveAsync(factory, Secure, keepOldHost: true), Outcome.Undone);

        Assert.True(await browser.PassesForwardAuthAsync(old));
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty((await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), Ct)).Settings.FormerHttp);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData(".example.test", true)]
    [InlineData(".example.test", false)]
    public async Task Moving_between_two_https_names_keeps_the_old_one_signed_in_when_the_proxy_hides_the_scheme(string? cookieDomain, bool passesPort)
    {
        var old = passesPort ? "https://old.example.test:8443" : "https://old.example.test";
        using var factory = await FactoryAsync("https://old.example.test:8443", cookieDomain);
        var browser = new Browser(factory) { PassesScheme = false };
        await browser.SignInAsync(old);
        var id = await SaveAsync(factory, Secure);

        Assert.True(await browser.SignedInAsync(old));
        await browser.SignOutAsync(old);
        await browser.SignInAsync(old);
        Assert.True(await browser.SignedInAsync(old));
        Assert.Contains(browser.Sent(old), c => c.Name == SessionCookie.SecureName);

        await EndAsync(factory, id, Outcome.Undone);
        Assert.True(await browser.SignedInAsync(old));
    }

    [Fact]
    public async Task The_retired_old_cookie_still_signs_in_at_the_old_address_while_the_move_waits()
    {
        using var factory = await FactoryAsync(Plain, ".example.test");
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(SigninSettings.Section, new SigninSettings { RetireLegacySessionCookie = true }, Ct));
        var browser = new Browser(factory);
        await browser.SignInAsync(Plain);
        await SaveAsync(factory, Secure);

        Assert.True(await browser.SignedInAsync(Plain));
        await browser.SignOutAsync(Plain);
        // The page itself, not a redirect to the new address.
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(Plain, "/signin"));
    }

    [Fact]
    public void Links_names_and_sign_ins_in_progress_follow_the_address_a_request_belongs_to()
    {
        var options = new HomePortOptions();
        using var services = new ServiceCollection().AddSingleton(options).BuildServiceProvider();
        options.Apply(Snapshot(new PendingAddress { OldPublicUrl = Plain }));

        var old = Request("http", Host + ":8080");
        Assert.Equal(Plain, SignInLinks.PortalBase(old));
        Assert.Equal(Plain + "/", OidcFlow.BaseUrl(old));
        Assert.Equal(GateHandshake.HostCookie, GateHandshake.CookieName(Request("http", "app.example.test"), GateHandshake.HostCookie));
        FlowCookies.Append(old, OidcPending.CookiePrefix, "a", new CookieOptions());
        Assert.StartsWith(OidcPending.CookiePrefix + "=a", old.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);

        var tried = Request("https", Host);
        Assert.Equal(Secure, SignInLinks.PortalBase(tried));
        Assert.Equal(Secure + "/", OidcFlow.BaseUrl(tried));
        Assert.Equal("__Host-" + GateHandshake.HostCookie, GateHandshake.CookieName(Request("https", "app.example.test"), GateHandshake.HostCookie));
        FlowCookies.Append(tried, OidcPending.CookiePrefix, "b", new CookieOptions());
        var name = tried.Response.Headers.SetCookie.ToString().Split('=')[0];
        Assert.NotEqual(OidcPending.CookiePrefix, name);

        // Confirmed halfway through a sign-in: the callback still finds what it started with.
        options.Apply(Snapshot(null));
        var back = Request("https", Host);
        back.Request.Headers.Cookie = name + "=b";
        Assert.Equal("b", FlowCookies.Read(back, OidcPending.CookiePrefix));
        Assert.Equal(Secure, SignInLinks.PortalBase(Request("http", Host + ":8080")));

        // Two addresses with the same scheme are told apart by the whole origin.
        options.Apply(Snapshot(new PendingAddress { OldPublicUrl = "https://old.example.test" }));
        Assert.Equal("https://old.example.test", SignInLinks.PortalBase(Request("https", "old.example.test")));
        Assert.Equal(Secure, SignInLinks.PortalBase(Request("https", Host)));
        // Behind a proxy that hides the scheme too, or the port.
        Assert.Equal("https://old.example.test", SignInLinks.PortalBase(Request("http", "old.example.test")));
        Assert.Equal(Secure, SignInLinks.PortalBase(Request("http", Host)));
        options.Apply(Snapshot(new PendingAddress { OldPublicUrl = Secure + ":8443" }));
        Assert.Equal(Secure + ":8443", SignInLinks.PortalBase(Request("http", Host + ":8443")));
        Assert.Equal(Secure, SignInLinks.PortalBase(Request("http", Host)));

        AddressSnapshot Snapshot(PendingAddress? pending) =>
            AddressSnapshot.From(options.Compose, new AddressSettings { Saved = new AddressValues { PublicUrl = Secure }, Pending = pending }).Snapshot;

        DefaultHttpContext Request(string scheme, string host)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            (http.Request.Scheme, http.Request.Host) = (scheme, new HostString(host));
            return http;
        }
    }

    private static Browser.Cookie Compat(IEnumerable<Browser.Cookie> cookies) =>
        cookies.First(c => c.Name.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal));

    private static async Task<HomePortFactory> FactoryAsync(string publicUrl, string? cookieDomain)
    {
        var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", publicUrl), ("HomePort:AdditionalHosts:0", "homeport"), .. cookieDomain is null ? [] : new[] { ("HomePort:CookieDomain", cookieDomain) }],
            TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = Start }),
        };
        await factory.UpdateAsync(async db =>
        {
            var user = new User { Username = "mover", GroupId = GroupLevels.Admin, Created = Start.UtcDateTime };
            user.PasswordHash = LocalPasswords.Hash(user, Password);
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct);
        });
        return factory;
    }

    private static async Task<string> SaveAsync(HomePortFactory factory, string publicUrl, bool keepOldHost = false)
    {
        var changes = factory.Services.GetRequiredService<AddressChanges>();
        await RunAsync(factory, async call => (await changes.SaveAsync(call with { Confirmation = Confirmed.Passed }, new AddressEdit(new AddressValues { PublicUrl = publicUrl }, new HashSet<string>(), keepOldHost, true), Host, null, Ct)).Error);
        await using var scope = factory.Services.CreateAsyncScope();
        return (await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), Ct)).Settings.Pending!.Id;
    }

    private static async Task EndAsync(HomePortFactory factory, string id, Outcome end)
    {
        var changes = factory.Services.GetRequiredService<AddressChanges>();
        switch (end)
        {
            case Outcome.Confirmed:
                await RunAsync(factory, call => changes.ConfirmAsync(call, id, Ct));
                break;
            case Outcome.Undone:
                await RunAsync(factory, call => AddressChanges.UndoAsync(call, id, Ct));
                break;
            default:
                ((ManualTimers)factory.Services.GetRequiredService<TimeProvider>()).Advance(AddressSettings.ConfirmWithinOnceReached);
                await changes.TickAsync(read: true, Ct);
                break;
        }
    }

    private static async Task RunAsync(HomePortFactory factory, Func<AdminCall, Task<AdminError?>> action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var admin = db.Users.Single(u => u.Username == "mover");
        Assert.Null(await AdminWrite.RunAsync(db, () => action(AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null))), Ct));
        await factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
    }

    /// <summary>
    /// Keeps cookies the way browsers do where it matters here: whatever the port, Secure ones only over https, and never
    /// replaced by a page over http.
    /// </summary>
    private sealed class Browser(HomePortFactory factory)
    {
        private readonly Dictionary<(string Name, string Domain), Cookie> _jar = [];

        internal sealed record Cookie(string Name, string Value, bool Secure);

        public bool PassesScheme { get; init; } = true;

        public void Plant(string name, string value) => _jar[(name, string.Empty)] = new Cookie(name, value, false);

        public IReadOnlyList<Cookie> Sent(string address) => [.. _jar.Values.Where(c => !c.Secure || IsHttps(address))];

        public async Task<bool> SignedInAsync(string address)
        {
            using var response = await SendAsync(address, HttpMethod.Get, "/api/v2/token/me");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return json.RootElement.GetProperty("response").GetProperty("data").GetProperty("loggedin").GetBoolean();
        }

        public async Task<HttpStatusCode> StatusAsync(string address, string path)
        {
            using var response = await SendAsync(address, HttpMethod.Get, path);
            return response.StatusCode;
        }

        public async Task<bool> PassesForwardAuthAsync(string address)
        {
            using var response = await SendAsync(address, HttpMethod.Get, "/auth/check?group=998", only: CompatKeys.CookiePrefix);
            return response.StatusCode == HttpStatusCode.OK;
        }

        public async Task SignInAsync(string address)
        {
            using var form = new FormUrlEncodedContent([new("username", "mover"), new("password", Password)]);
            using var response = await SendAsync(address, HttpMethod.Post, "/api/v2/login", form);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        public async Task SignOutAsync(string address)
        {
            using var response = await SendAsync(address, HttpMethod.Get, "/api/v2/logout");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        private static bool IsHttps(string address) => address.StartsWith("https:", StringComparison.Ordinal);

        private async Task<HttpResponseMessage> SendAsync(string address, HttpMethod method, string path, HttpContent? content = null, string? only = null)
        {
            var seen = PassesScheme ? address : address.Replace("https:", "http:", StringComparison.Ordinal);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(seen), AllowAutoRedirect = false, HandleCookies = false });
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, SigninFixture.NewIp());
            var sent = Sent(address).Where(c => only is null || c.Name.StartsWith(only, StringComparison.Ordinal) || c.Name.Contains("homeport", StringComparison.Ordinal)).ToList();
            if (sent.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", sent.Select(c => $"{c.Name}={c.Value}")));
            }

            var response = await client.SendAsync(request, Ct);
            foreach (var header in SigninFixture.SetCookies(response))
            {
                Store(address, header);
            }

            return response;
        }

        private void Store(string address, string header)
        {
            var parts = header.Split(';', StringSplitOptions.TrimEntries);
            var pair = parts[0].Split('=', 2);
            var secure = parts.Contains("secure", StringComparer.OrdinalIgnoreCase);
            var domain = parts.FirstOrDefault(p => p.StartsWith("domain=", StringComparison.OrdinalIgnoreCase))?[7..].TrimStart('.') ?? string.Empty;
            if (!IsHttps(address) && (secure || _jar.Values.Any(c => c.Name == pair[0] && c.Secure)))
            {
                return;
            }

            if (parts.Any(p => p.StartsWith("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)))
            {
                _jar.Remove((pair[0], domain));
            }
            else
            {
                _jar[(pair[0], domain)] = new Cookie(pair[0], pair[1], secure);
            }
        }
    }
}
