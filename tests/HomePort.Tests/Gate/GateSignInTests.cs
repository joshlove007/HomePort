using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Users.Avatars;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>
/// Signing in to a gated app the way a browser does: following every redirect, and sending each host only its own
/// cookies. HomePort's session cookie never leaves HomePort's host, so this catches apps that would send the browser
/// back to sign in forever.
/// </summary>
public sealed class GateSignInTests
{
    private const string PublicUrl = "https://portal.example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_app_added_with_the_default_settings_signs_in_without_a_shared_cookie_domain()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("defaults-admin", GroupLevels.Admin);
        await AddAppWithDefaultsAsync(factory, admin, "grafana.example.com", backend.Url);
        var browser = await Browser.SignedInAsync(factory, admin);

        var (response, redirects) = await browser.FollowAsync(new Uri("https://grafana.example.com/dashboards"));
        using var _ = response;
        var echo = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/dashboards", echo.GetProperty("path").GetString());
        Assert.Equal(admin.Username, echo.GetProperty("headers").GetProperty("remote-user").GetString());
        // A handshake through HomePort (3 hops), never the sign-in page.
        Assert.Equal(3, redirects);
        Assert.True(factory.Services.GetRequiredService<GateConfig>().Match(new Microsoft.AspNetCore.Http.HostString("grafana.example.com"))!.HostOnlyCookie);
    }

    [Fact]
    public async Task The_strict_csp_bar_profile_uses_the_apps_host_only_homeport_session()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("bar-host-admin", GroupLevels.Admin);
        var files = factory.Services.GetRequiredService<AvatarFiles>();
        var image = await files.SaveAsync(HomePort.Tests.Avatars.TestImages.Png, upload: true, Cancel);
        await factory.UpdateAsync(async db =>
        {
            (await db.Users.FindAsync([admin.Id], Cancel))!.Image = image;
            await db.SaveChangesAsync(Cancel);
        });
        var appId = await AddAppWithDefaultsAsync(factory, admin, "bar-host.example.com", backend.Url);
        await factory.UpdateAsync(db => db.GatedApps.Where(a => a.Id == appId).ExecuteUpdateAsync(a => a.SetProperty(x => x.InjectBar, true), Cancel));
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        var browser = await Browser.SignedInAsync(factory, admin);
        (await browser.FollowAsync(new Uri("https://bar-host.example.com/"))).Response.Dispose();

        using var profile = await browser.GetAsync(new Uri("https://bar-host.example.com/.homeport/bar-profile"));
        using var json = JsonDocument.Parse(await profile.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        Assert.True(json.RootElement.GetProperty("signedIn").GetBoolean());
        Assert.Equal(PublicUrl + "/admin", json.RootElement.GetProperty("admin").GetString());
        Assert.False(json.RootElement.TryGetProperty("groups", out _));
        Assert.Contains("private", profile.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Contains("no-store", profile.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal("same-origin", profile.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        var avatar = json.RootElement.GetProperty("avatar").GetString()!;
        Assert.StartsWith("https://bar-host.example.com/.homeport/bar-avatar?v=", avatar, StringComparison.Ordinal);
        using var picture = await browser.GetAsync(new Uri(avatar));
        Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
        Assert.Equal("image/png", picture.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HomePort.Tests.Avatars.TestImages.Png, await picture.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task An_open_host_only_app_can_start_the_handshake_from_the_strict_csp_bar()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("bar-open-admin", GroupLevels.Admin);
        var appId = await AddAppWithDefaultsAsync(factory, admin, "bar-open.example.com", backend.Url);
        await factory.UpdateAsync(db => db.GatedApps.Where(a => a.Id == appId).ExecuteUpdateAsync(a =>
            a.SetProperty(x => x.Mode, GateMode.Open).SetProperty(x => x.InjectBar, true), Cancel));
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        var browser = await Browser.SignedInAsync(factory, admin);

        using var unknown = await browser.GetAsync(new Uri("https://bar-open.example.com/.homeport/bar-profile"));
        using var json = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("signedIn").ValueKind);
        var signIn = json.RootElement.GetProperty("signInUrl").GetString()!;
        Assert.Equal("https://bar-open.example.com/.homeport/bar-signin", signIn);

        var (response, redirects) = await browser.FollowAsync(new Uri(signIn));
        using var _ = response;
        Assert.True(redirects > 0);
        using var known = await browser.GetAsync(new Uri("https://bar-open.example.com/.homeport/bar-profile"));
        using var signedIn = JsonDocument.Parse(await known.Content.ReadAsStringAsync(Cancel));
        Assert.True(signedIn.RootElement.GetProperty("signedIn").GetBoolean());
        Assert.Equal(PublicUrl + "/admin", signedIn.RootElement.GetProperty("admin").GetString());
    }

    [Fact]
    public async Task An_app_the_shared_cookie_doesnt_reach_stops_at_a_card_and_shows_as_looping()
    {
        await using var backend = await GateBackend.StartAsync();
        // A shared cookie domain and an app set to read the shared cookie (new apps use the handshake; this one was switched
        // off it), but this browser never got the shared cookie (a sign-in from before it was set, say).
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain)] };
        var admin = await factory.AddUserAsync("loop-admin", GroupLevels.Admin);
        var appId = await AddAppWithDefaultsAsync(factory, admin, "shared.example.com", backend.Url);
        await factory.UpdateAsync(db => db.GatedApps.Where(a => a.Id == appId).ExecuteUpdateAsync(a => a.SetProperty(x => x.HostOnlyCookie, false), Cancel));
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        var browser = await Browser.SignedInAsync(factory, admin);

        var (response, redirects) = await browser.FollowAsync(new Uri("https://shared.example.com/"));
        using var _ = response;
        var page = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("shared.example.com didn&#x27;t get it", page, StringComparison.Ordinal);
        Assert.Contains("Use a cookie of this host only", page, StringComparison.Ordinal);
        Assert.True(redirects < 20, $"{redirects} redirects");
        Assert.NotNull(factory.Services.GetRequiredService<GateSignInLoops>().LastLoop(appId));

        // "Try again" gets a fresh run of trips, not the card straight away...
        var (again, retryRedirects) = await browser.FollowAsync(new Uri("https://shared.example.com/"));
        using (again)
        {
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            Assert.True(retryRedirects > 2, $"{retryRedirects} redirects");
        }

        // ...and once the app is set to sign in with the handshake, the loop is forgotten and the browser gets in.
        await factory.UpdateAsync(db => db.GatedApps.Where(a => a.Id == appId).ExecuteUpdateAsync(a => a.SetProperty(x => x.HostOnlyCookie, true), Cancel));
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        var (fixedResponse, _) = await browser.FollowAsync(new Uri("https://shared.example.com/"));
        using (fixedResponse)
        {
            Assert.Equal(HttpStatusCode.OK, fixedResponse.StatusCode);
            Assert.Equal(admin.Username, JsonElement.Parse(await fixedResponse.Content.ReadAsStringAsync(Cancel)).GetProperty("headers").GetProperty("remote-user").GetString());
        }

        Assert.Null(factory.Services.GetRequiredService<GateSignInLoops>().LastLoop(appId));
    }

    [Fact]
    public async Task A_handshake_whose_cookie_never_sticks_stops_at_a_card()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("sticky-admin", GroupLevels.Admin);
        var appId = await AddAppWithDefaultsAsync(factory, admin, "framed.example.com", backend.Url);
        // As inside a frame of another site: the app's host cookie is refused.
        var browser = await Browser.SignedInAsync(factory, admin, refuses: name => name.EndsWith(GateHandshake.HostCookie, StringComparison.Ordinal));

        var (response, redirects) = await browser.FollowAsync(new Uri("https://framed.example.com/"));
        using var _ = response;
        var page = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("framed.example.com didn&#x27;t get it", page, StringComparison.Ordinal);
        Assert.Contains("its own window", page, StringComparison.Ordinal);
        Assert.True(redirects < 20, $"{redirects} redirects");
        Assert.NotNull(factory.Services.GetRequiredService<GateSignInLoops>().LastLoop(appId));
    }

    [Fact]
    public async Task The_tab_editors_sign_in_check_reads_the_handshake_and_the_loop_check()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("check-admin", GroupLevels.Admin);
        var looper = await factory.AddUserAsync("check-looper", GroupLevels.Admin);
        var appId = await AddAppWithDefaultsAsync(factory, admin, "checked.example.com", backend.Url);
        var since = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5);
        var browser = await Browser.SignedInAsync(factory, admin);
        var refused = await Browser.SignedInAsync(factory, looper, refuses: name => name.EndsWith(GateHandshake.HostCookie, StringComparison.Ordinal));
        var session = await SessionOfAsync(factory, admin);
        var looping = await SessionOfAsync(factory, looper);

        var check = new AppSignInCheck(appId, session, since);
        var loopCheck = new AppSignInCheck(appId, looping, since);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(AppSignInState.Waiting, await ReadAsync(factory, check, now));

        // HomePort issued a code that hasn't come back to the app's host: a moment is normal, ten seconds isn't.
        await AddCodeAsync(factory, appId, session, "unredeemed", now);
        Assert.Equal(AppSignInState.Waiting, await ReadAsync(factory, check, now));
        Assert.Equal(AppSignInState.HandedOver, await ReadAsync(factory, check, now + AppSignInCheck.HandOverTakes));

        (await browser.FollowAsync(new Uri("https://checked.example.com/"))).Response.Dispose();
        (await refused.FollowAsync(new Uri("https://checked.example.com/"))).Response.Dispose();

        // First seen redeemed, it could still be the start of a loop; still the newest a moment later, it's signed in.
        now = DateTimeOffset.UtcNow;
        Assert.Equal(AppSignInState.Waiting, await ReadAsync(factory, check, now));
        Assert.Equal(AppSignInState.SignedIn, await ReadAsync(factory, check, now + AppSignInCheck.SettleFor));
        Assert.Equal(AppSignInState.Loops, await ReadAsync(factory, loopCheck, now));

        // A newer code that never arrives (after an earlier one did) is a failed hand-off, not a sign-in.
        await AddCodeAsync(factory, appId, session, "newer", now + TimeSpan.FromSeconds(1));
        Assert.Equal(AppSignInState.HandedOver, await ReadAsync(factory, check, now + AppSignInCheck.HandOverTakes + TimeSpan.FromSeconds(1)));

        // A code from before the check started says nothing about it.
        Assert.Equal(AppSignInState.Waiting, await ReadAsync(factory, new AppSignInCheck(appId, session, now + TimeSpan.FromMinutes(2)), now));
    }

    private static async Task<AppSignInState> ReadAsync(HomePortFactory factory, AppSignInCheck check, DateTimeOffset now)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await check.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), factory.Services.GetRequiredService<GateSignInLoops>(), now, Cancel);
    }

    private static Task AddCodeAsync(HomePortFactory factory, int appId, string sessionId, string id, DateTimeOffset issued) =>
        factory.UpdateAsync(async db =>
        {
            db.GateHandshakeCodes.Add(new GateHandshakeCode { Id = id, AppId = appId, SessionId = sessionId, Expires = (issued + GateHandshake.CodeLifetime).UtcDateTime });
            await db.SaveChangesAsync(Cancel);
        });

    private static async Task<string> SessionOfAsync(HomePortFactory factory, User user)
    {
        var id = string.Empty;
        await factory.UpdateAsync(async db => id = await db.Sessions.Where(s => s.UserId == user.Id && !s.Revoked).Select(s => s.Id).SingleAsync(Cancel));
        return id;
    }

    /// <summary>What Admin > Gate's Add app saves when only the host, the backend and "local backend" are filled in.</summary>
    private static async Task<int> AddAppWithDefaultsAsync(HomePortFactory factory, User admin, string host, string backendUrl)
    {
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        var form = new GateAppForm { Host = host, BackendUrl = backendUrl, AllowLocalBackend = true };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            Assert.Null(await GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done));
            Assert.Null(await GateAdmin.SaveSettingsAsync(db, caller, TimeProvider.System, options, true, null, Confirmed.Done));
        }

        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        return factory.Services.GetRequiredService<GateConfig>().Match(new Microsoft.AspNetCore.Http.HostString(host))!.Id;
    }

    /// <summary>
    /// Follows redirects across hosts like a browser behind an https reverse proxy, and keeps every cookie on the host
    /// that set it (as host-only cookies are; a Domain attribute is ignored, so no shared cookie ever arrives).
    /// </summary>
    private sealed class Browser(HttpClient client, Func<string, bool> refuses)
    {
        private readonly Dictionary<(string Host, string Name), string> _cookies = [];

        public static async Task<Browser> SignedInAsync(HomePortFactory factory, User user, Func<string, bool>? refuses = null)
        {
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var browser = new Browser(client, refuses ?? (_ => false));
            using var signIn = await browser.GetAsync(new Uri($"{PublicUrl}/test/signin?user={user.Id}"));
            signIn.EnsureSuccessStatusCode();
            return browser;
        }

        public async Task<(HttpResponseMessage Response, int Redirects)> FollowAsync(Uri url)
        {
            for (var redirects = 0; ; redirects++)
            {
                var response = await GetAsync(url);
                if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.SeeOther) || redirects == 30)
                {
                    return (response, redirects);
                }

                url = new Uri(url, response.Headers.Location!);
                response.Dispose();
            }
        }

        public async Task<HttpResponseMessage> GetAsync(Uri url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url.PathAndQuery, UriKind.Relative));
            request.Headers.Host = url.Host;
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
            request.Headers.Add("Sec-Fetch-Mode", "navigate");
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
            request.Headers.Add("X-Forwarded-For", "10.20.30.40");
            request.Headers.Add("X-Forwarded-Proto", url.Scheme);
            var cookies = _cookies.Where(pair => pair.Key.Host == url.Host).Select(pair => $"{pair.Key.Name}={pair.Value}").ToList();
            if (cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", cookies));
            }

            var response = await client.SendAsync(request, Cancel);
            foreach (var setCookie in SigninFixture.SetCookies(response))
            {
                var pair = setCookie.Split(';')[0].Split('=', 2);
                var expired = pair[1].Length == 0 || setCookie.Contains("1970", StringComparison.Ordinal);
                if (expired)
                {
                    _cookies.Remove((url.Host, pair[0]));
                }
                else if (!refuses(pair[0]))
                {
                    _cookies[(url.Host, pair[0])] = pair[1];
                }
            }

            return response;
        }
    }
}
