using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations.PlexTv;
using HomePort.Tests.Oidc;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Sso.Plex;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Plex;

/// <summary>Linking a Plex account with plex.tv's PIN sign-in, and the <c>mpt</c> cookie Plex SSO sets from it.</summary>
public sealed partial class PlexSsoTests(PlexSsoTests.Fixture fixture) : IClassFixture<PlexSsoTests.Fixture>
{
    private const string Token = "synthetic-plex-token-0123";

    public sealed class Fixture : IDisposable
    {
        internal FakePlexTv PlexTv { get; } = new();

        public HomePortFactory Factory { get; }

        public Fixture()
        {
            Factory = new HomePortFactory
            {
                ConfigureServices = services => services.AddHttpClient<PlexTvClient>().ConfigurePrimaryHttpMessageHandler(() => PlexTv),
            };
        }

        public void Dispose() => Factory.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    private FakePlexTv PlexTv => fixture.PlexTv;

    [Fact]
    public async Task Linking_stores_the_token_encrypted_and_signs_plex_in_for_this_session()
    {
        await EnableAsync(true);
        var user = await Factory.AddUserAsync("plex-linker", GroupLevels.User);
        using var client = await Factory.SignedInClientAsync(user);

        using var link = await PostAsync(client, PlexSso.LinkPath);
        Assert.Equal(HttpStatusCode.Redirect, link.StatusCode);
        Assert.Equal("/account/security?plex=continue#plex", link.Headers.Location!.OriginalString);
        var pinId = PlexTv.LastPinId;
        var code = PlexTv.CodeOf(pinId);
        var pinCookie = SigninFixture.FindCookie(link, PlexPendingPin.CookieName);
        Assert.NotNull(pinCookie);
        Assert.DoesNotContain(code, pinCookie.Value.Value, StringComparison.Ordinal);

        // plex.tv knows this install by its uuid, the one the compat session cookie is named after.
        var clientId = await WithScopeAsync(async s => (await s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Ct))[CompatKeys.CookiePrefix.Length..]);
        Assert.All(PlexTv.Requests, r => Assert.Equal((clientId, "HomePort"), (r.ClientId, r.Product)));

        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/account/security?plex=continue", UriKind.Relative), Ct));
        Assert.Contains(
            $"https://app.plex.tv/auth#?clientID={clientId}&code={code}&context%5Bdevice%5D%5Bproduct%5D=HomePort&forwardUrl={Uri.EscapeDataString("http://localhost/account/plex/callback")}",
            page,
            StringComparison.Ordinal);
        Assert.Contains("data-hp-plex-auth=\"open\"", page, StringComparison.Ordinal);

        PlexTv.Approve(pinId, Token);
        using var callback = await client.GetAsync(new Uri(PlexSso.CallbackPath, UriKind.Relative), Ct);

        Assert.Equal("/account/security?plex=linked#plex", callback.Headers.Location!.OriginalString);
        Assert.Equal(Token, SigninFixture.FindCookie(callback, "mpt")?.Value);
        var mpt = Assert.Single(SigninFixture.SetCookies(callback), c => c.StartsWith("mpt=", StringComparison.Ordinal));
        Assert.DoesNotContain("httponly", mpt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(SigninFixture.SetCookies(callback), c => c.StartsWith(PlexPendingPin.CookieName + "=;", StringComparison.Ordinal));

        var (stored, raw, audited) = await WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            var name = PlexSsoSettings.TokenSecretName(user.Id);
            return (
                await s.GetRequiredService<SecretStore>().GetAsync(name, Ct),
                await db.Secrets.Where(x => x.Name == name).Select(x => x.ProtectedValue).SingleAsync(Ct),
                await db.AuditLog.AnyAsync(a => a.UserId == user.Id && a.Action == "user.plex.link", Ct));
        });
        Assert.Equal(Token, stored);
        Assert.DoesNotContain(Token, raw, StringComparison.Ordinal);
        Assert.True(audited);

        var linked = await client.GetStringAsync(new Uri("/account/security?plex=linked", UriKind.Relative), Ct);
        Assert.Contains("Unlink Plex account", linked, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, linked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pin_not_yet_approved_is_pending_and_one_plex_forgot_has_expired()
    {
        await EnableAsync(true);
        var user = await Factory.AddUserAsync("plex-waiting", GroupLevels.User);
        using var client = await Factory.SignedInClientAsync(user);
        using var link = await PostAsync(client, PlexSso.LinkPath);
        var pinId = PlexTv.LastPinId;

        var checksBefore = PlexTv.Requests.Count;
        using var pending = await client.GetAsync(new Uri(PlexSso.CallbackPath, UriKind.Relative), Ct);

        Assert.Equal("/account/security?plex=pending#plex", pending.Headers.Location!.OriginalString);
        Assert.Equal(3, PlexTv.Requests.Count - checksBefore);
        Assert.DoesNotContain(SigninFixture.SetCookies(pending), c => c.StartsWith(PlexPendingPin.CookieName, StringComparison.Ordinal));

        PlexTv.Forget(pinId);
        using var expired = await client.GetAsync(new Uri(PlexSso.CallbackPath, UriKind.Relative), Ct);

        Assert.Equal("/account/security?plex=expired#plex", expired.Headers.Location!.OriginalString);
        Assert.Contains(SigninFixture.SetCookies(expired), c => c.StartsWith(PlexPendingPin.CookieName + "=;", StringComparison.Ordinal));
        Assert.False(await HasTokenAsync(user.Id));
    }

    [Fact]
    public async Task A_pending_pin_only_works_for_the_session_that_started_it()
    {
        await EnableAsync(true);
        var owner = await Factory.AddUserAsync("plex-owner", GroupLevels.User);
        var other = await Factory.AddUserAsync("plex-other", GroupLevels.User);
        var ownerSession = await SessionCookieAsync(owner);
        using var start = await SendAsync(HttpMethod.Get, "/account/security", ownerSession);
        var antiforgery = AntiforgeryCookie(start);
        using var link = await SendAsync(HttpMethod.Post, PlexSso.LinkPath, $"{ownerSession}; {antiforgery}", AntiforgeryField(await start.Content.ReadAsStringAsync(Ct)));
        var pinCookie = SigninFixture.FindCookie(link, PlexPendingPin.CookieName)!.Value;
        PlexTv.Approve(PlexTv.LastPinId, Token);

        foreach (var session in new[] { await SessionCookieAsync(owner), await SessionCookieAsync(other) })
        {
            using var stolen = await SendAsync(HttpMethod.Get, PlexSso.CallbackPath, $"{session}; {pinCookie.Name}={pinCookie.Value}");
            Assert.Equal("/account/security?plex=expired#plex", stolen.Headers.Location!.OriginalString);
        }

        Assert.False(await HasTokenAsync(owner.Id));
        Assert.False(await HasTokenAsync(other.Id));

        using var own = await SendAsync(HttpMethod.Get, PlexSso.CallbackPath, $"{ownerSession}; {pinCookie.Name}={pinCookie.Value}");
        Assert.Equal("/account/security?plex=linked#plex", own.Headers.Location!.OriginalString);
        Assert.True(await HasTokenAsync(owner.Id));
    }

    [Fact]
    public async Task Unlinking_removes_the_token_and_the_cookie()
    {
        await EnableAsync(true);
        var user = await Factory.AddUserAsync("plex-unlinker", GroupLevels.User);
        await StoreTokenAsync(user.Id);
        using var client = await Factory.SignedInClientAsync(user);

        using var unlink = await PostAsync(client, PlexSso.UnlinkPath);

        Assert.Equal("/account/security?plex=unlinked#plex", unlink.Headers.Location!.OriginalString);
        var deleted = Assert.Single(SigninFixture.SetCookies(unlink), c => c.StartsWith("mpt=", StringComparison.Ordinal));
        Assert.Contains("expires=Thu, 01 Jan 1970", deleted, StringComparison.OrdinalIgnoreCase);
        Assert.False(await HasTokenAsync(user.Id));
        Assert.True(await WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.UserId == user.Id && a.Action == "user.plex.unlink", Ct)));
    }

    [Fact]
    public async Task Linking_needs_plex_sso_on_a_signed_in_person_and_the_pages_antiforgery_token()
    {
        await EnableAsync(false);
        var user = await Factory.AddUserAsync("plex-refused", GroupLevels.User);
        using var client = await Factory.SignedInClientAsync(user);
        var before = PlexTv.Requests.Count;

        var page = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        Assert.DoesNotContain("Link Plex account", page, StringComparison.Ordinal);
        using var disabled = await PostAsync(client, PlexSso.LinkPath);
        Assert.Equal("/account/security?plex=disabled#plex", disabled.Headers.Location!.OriginalString);

        await EnableAsync(true);
        using var forged = await client.PostAsync(new Uri(PlexSso.LinkPath, UriKind.Relative), new FormUrlEncodedContent([new("__RequestVerificationToken", "forged")]), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using var anonymous = await Factory.AnonymousClient().PostAsync(new Uri(PlexSso.LinkPath, UriKind.Relative), null, Ct);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Contains(AuthSetup.SignInPath, anonymous.Headers.Location!.OriginalString, StringComparison.Ordinal);

        Assert.Equal(before, PlexTv.Requests.Count);
    }

    [Fact]
    public async Task When_plex_tv_fails_or_answers_oddly_nothing_is_stored_or_logged()
    {
        await EnableAsync(true);
        var user = await Factory.AddUserAsync("plex-outage", GroupLevels.User);
        using var client = await Factory.SignedInClientAsync(user);
        try
        {
            PlexTv.Outage = HttpStatusCode.ServiceUnavailable;
            using var down = await PostAsync(client, PlexSso.LinkPath);
            Assert.Equal("/account/security?plex=error#plex", down.Headers.Location!.OriginalString);
            PlexTv.Outage = null;

            using var link = await PostAsync(client, PlexSso.LinkPath);
            var code = PlexTv.CodeOf(PlexTv.LastPinId);
            foreach (var answer in new Func<HttpResponseMessage>[]
            {
                () => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example/pins") } },
                () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":1,"code":"x","authToken":"bad token; Path=/"}""", System.Text.Encoding.UTF8, "application/json") },
                () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 70_000)) },
            })
            {
                PlexTv.CheckAnswer = answer;
                using var odd = await client.GetAsync(new Uri(PlexSso.CallbackPath, UriKind.Relative), Ct);
                Assert.Equal("/account/security?plex=error#plex", odd.Headers.Location!.OriginalString);
            }

            Assert.False(await HasTokenAsync(user.Id));
            Assert.DoesNotContain(Factory.Logs.Entries, e => e.Message.Contains(code, StringComparison.Ordinal) || e.Message.Contains("bad token", StringComparison.Ordinal));
        }
        finally
        {
            PlexTv.Outage = null;
            PlexTv.CheckAnswer = null;
        }
    }

    [Fact]
    public async Task A_sign_in_without_a_linked_token_deletes_an_earlier_mpt()
    {
        await EnableAsync(true);
        var linked = await AddPasswordUserAsync("plex-earlier", "correct horse battery");
        await AddPasswordUserAsync("plex-later", "correct horse battery");
        await StoreTokenAsync(linked.Id);
        using var first = await LoginAsync("plex-earlier");
        Assert.Equal(Token, SigninFixture.FindCookie(first.Response, "mpt")?.Value);

        using var second = await SigninFixture.CompatLoginAsync(first.Client, SigninFixture.NewIp(), ("username", "plex-later"), ("password", "correct horse battery"));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Null(SigninFixture.FindCookie(second, "mpt"));
        Assert.Contains(SigninFixture.SetCookies(second), IsMptDeletion);
    }

    [Fact]
    public async Task Mpt_is_deleted_once_its_session_is_revoked_or_plex_sso_is_turned_off()
    {
        await EnableAsync(true);
        var user = await AddPasswordUserAsync("plex-revoked", "correct horse battery");
        await StoreTokenAsync(user.Id);

        using (var revoked = await LoginAsync("plex-revoked"))
        {
            Assert.Equal(Token, SigninFixture.FindCookie(revoked.Response, "mpt")?.Value);
            using var stillSignedIn = await revoked.Client.GetAsync(new Uri("/", UriKind.Relative), Ct);
            Assert.DoesNotContain(SigninFixture.SetCookies(stillSignedIn), c => c.StartsWith("mpt=", StringComparison.Ordinal));

            await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
            // Authorization refuses this page for a revoked session; the cookie is still deleted on the way out.
            using var refused = await revoked.Client.GetAsync(new Uri("/account/security", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Contains(SigninFixture.SetCookies(refused), IsMptDeletion);
            using var afterRevoke = await revoked.Client.GetAsync(new Uri("/", UriKind.Relative), Ct);
            Assert.DoesNotContain(SigninFixture.SetCookies(afterRevoke), c => c.StartsWith("mpt=", StringComparison.Ordinal));
        }

        using var turnedOff = await LoginAsync("plex-revoked");
        Assert.Equal(Token, SigninFixture.FindCookie(turnedOff.Response, "mpt")?.Value);
        await EnableAsync(false);
        using var afterOff = await turnedOff.Client.GetAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains(SigninFixture.SetCookies(afterOff), IsMptDeletion);
    }

    [Fact]
    public async Task Only_signed_in_people_get_the_plex_sso_flag_and_only_while_it_is_on()
    {
        await EnableAsync(true);
        // Guests: the portal (with no guest tabs, its small hand-off-to-sign-in page) and the sign-in page's own layout.
        using var anonymous = await Factory.AnonymousClient().GetAsync(new Uri("/", UriKind.Relative), Ct);
        var anonymousPage = await anonymous.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.Contains("hp-portal", anonymousPage, StringComparison.Ordinal);
        Assert.Contains("js/plex-sso", anonymousPage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-plex-sso", anonymousPage, StringComparison.Ordinal);
        var signInPage = await Factory.AnonymousClient().GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);
        Assert.Contains("js/plex-sso", signInPage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-plex-sso", signInPage, StringComparison.Ordinal);

        using var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("plex-flagged", GroupLevels.User));
        var page = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        // The bridge script carries the flag and comes before the portal markup (and so before any tab iframe).
        var bridge = PlexBridgeScript().Match(page);
        Assert.True(bridge.Success);
        Assert.True(bridge.Index < page.IndexOf("class=\"hp-portal\"", StringComparison.Ordinal));
        Assert.True(bridge.Index < page.IndexOf("<main", StringComparison.Ordinal));
        Assert.True(bridge.Index < page.IndexOf("js/portal", StringComparison.Ordinal));

        await EnableAsync(false);
        Assert.DoesNotContain("data-plex-sso", await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_lookup_in_the_sign_in_hook_still_deletes_the_earlier_mpt()
    {
        var user = await Factory.AddUserAsync("plex-broken-settings", GroupLevels.User);
        await Factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == PlexSsoSettings.Section).ExecuteDeleteAsync(Ct);
            db.Settings.Add(new SettingsSection { Name = PlexSsoSettings.Section, Json = "{ not json", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });
        try
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Headers.Cookie = "mpt=earlier-person-token-0123";
            http.User = Sessions.CreatePrincipal(user.Id, user.Username, user.GroupId, "session-id");

            await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
                PlexSso.OnSignedInAsync(new SignInEvent(http, user, "local", null, new Dictionary<string, string>()), Ct));

            Assert.Contains(http.Response.Headers.SetCookie, c => c is not null && IsMptDeletion(c));
        }
        finally
        {
            await Factory.UpdateAsync(db => db.Settings.Where(s => s.Name == PlexSsoSettings.Section).ExecuteDeleteAsync(Ct));
        }
    }

    [Fact]
    public async Task A_password_sign_in_with_a_token_returns_to_a_local_path_through_the_continue_page()
    {
        await EnableAsync(true);
        var linked = await AddPasswordUserAsync("plex-page-linked", "correct horse battery");
        await AddPasswordUserAsync("plex-page-plain", "correct horse battery");
        await StoreTokenAsync(linked.Id);

        using var client = Factory.AnonymousClient();
        using var signIn = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "?rd=%2Fplex%2Fweb%2F", "signin", ("Username", "plex-page-linked"), ("Password", "correct horse battery"));

        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Equal("/sso/plex/continue?rd=%2Fplex%2Fweb%2F", PathOf(signIn));
        Assert.Equal(Token, SigninFixture.FindCookie(signIn, "mpt")?.Value);

        var page = await client.GetStringAsync(new Uri(PathOf(signIn), UriKind.Relative), Ct);
        Assert.Matches(PlexBridgeScript(), page);
        Assert.Contains("href=\"/plex/web/\" data-hp-plex-continue", page, StringComparison.Ordinal);

        using var plainClient = Factory.AnonymousClient();
        using var plain = await SigninFixture.PostSignInPageAsync(plainClient, SigninFixture.NewIp(), "?rd=%2Fplex%2Fweb%2F", "signin", ("Username", "plex-page-plain"), ("Password", "correct horse battery"));
        Assert.Equal("/sso/plex/continue?rd=%2Fplex%2Fweb%2F", PathOf(plain));
        Assert.Null(SigninFixture.FindCookie(plain, "mpt"));
    }

    [Fact]
    public async Task After_an_ended_session_with_no_mpt_left_the_next_sign_in_still_passes_the_continue_page()
    {
        await EnableAsync(true);
        var linked = await AddPasswordUserAsync("plex-ended-linked", "correct horse battery");
        await AddPasswordUserAsync("plex-ended-next", "correct horse battery");
        await StoreTokenAsync(linked.Id);
        using var client = Factory.AnonymousClient();
        using (var first = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", "plex-ended-linked"), ("Password", "correct horse battery")))
        {
            Assert.Equal(Token, SigninFixture.FindCookie(first, "mpt")?.Value);
        }

        // The session is revoked; the next request deletes mpt, so the browser arrives at the next sign-in without one.
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == linked.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
        using (var ended = await client.GetAsync(new Uri("/", UriKind.Relative), Ct))
        {
            Assert.Contains(SigninFixture.SetCookies(ended), IsMptDeletion);
        }

        using var next = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "?rd=%2Fplex%2Fweb%2F", "signin", ("Username", "plex-ended-next"), ("Password", "correct horse battery"));
        Assert.Equal("/sso/plex/continue?rd=%2Fplex%2Fweb%2F", PathOf(next));
        Assert.DoesNotContain(SigninFixture.SetCookies(next), c => c.StartsWith("mpt=", StringComparison.Ordinal));

        // With Plex SSO turned off since, too: the continue page's script then removes what it stored.
        await EnableAsync(false);
        using var offClient = Factory.AnonymousClient();
        using var off = await SigninFixture.PostSignInPageAsync(offClient, SigninFixture.NewIp(), "?rd=%2Fplex%2Fweb%2F", "signin", ("Username", "plex-ended-next"), ("Password", "correct horse battery"));
        Assert.Equal("/sso/plex/continue?rd=%2Fplex%2Fweb%2F", PathOf(off));
        var page = await offClient.GetStringAsync(new Uri(PathOf(off), UriKind.Relative), Ct);
        Assert.Contains("js/plex-sso", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-plex-sso", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_plex_sso_ever_configured_sign_ins_go_straight_on()
    {
        await AddPasswordUserAsync("plex-never", "correct horse battery");
        await Factory.UpdateAsync(db => db.Settings.Where(s => s.Name == PlexSsoSettings.Section).ExecuteDeleteAsync(Ct));

        using var client = Factory.AnonymousClient();
        using var signIn = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "?rd=%2Fplex%2Fweb%2F", "signin", ("Username", "plex-never"), ("Password", "correct horse battery"));

        Assert.Equal("/plex/web/", PathOf(signIn));
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example/")]
    [InlineData("/sso/plex/continue?rd=%2Fx")]
    [InlineData("/api/v2/status")]
    [InlineData("/plex/../api/v2/status")]
    public async Task The_continue_page_only_goes_on_to_a_homeport_path(string returnUrl)
    {
        using var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("plex-continue-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User));

        var page = await client.GetStringAsync(new Uri("/sso/plex/continue?rd=" + Uri.EscapeDataString(returnUrl), UriKind.Relative), Ct);

        Assert.Contains("href=\"/\" data-hp-plex-continue", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Oidc_sign_ins_that_set_or_replace_a_token_return_to_a_local_path_through_the_continue_page()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync();
        var user = await test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        await test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        await using (var scope = test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(PlexSsoSettings.Section, new PlexSsoSettings { Enabled = true }, Ct);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PlexSsoSettings.TokenSecretName(user.Id), Token, Ct);
        }

        using var client = test.Client();
        using var callback = await OidcSignInAsync(test, client);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/sso/plex/continue?rd=%2Fplex%2Fweb%2F", PathOf(callback));
        Assert.Equal(Token, SigninFixture.FindCookie(callback, "mpt")?.Value);

        // Bob, who never linked Plex, signs in on the same browser: Alice's mpt goes, and the continue page's script
        // removes the token it stored for her before Plex Web loads.
        var bob = await test.AddUserAsync("bob", GroupLevels.User, "bob@example.test");
        await test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-bob", UserId = bob.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        test.Idp.Claims = FakeIdp.Person("sub-bob", "bob", "bob@example.test");
        using var switched = await OidcSignInAsync(test, client);

        Assert.Equal(HttpStatusCode.Redirect, switched.StatusCode);
        Assert.Equal("/sso/plex/continue?rd=%2Fplex%2Fweb%2F", PathOf(switched));
        Assert.Null(SigninFixture.FindCookie(switched, "mpt"));
        Assert.Contains(SigninFixture.SetCookies(switched), IsMptDeletion);

        // OIDC redirects to the return path as given: one that only starts like the continue page still goes through it.
        using var lookalike = await OidcSignInAsync(test, client, "/sso/plex/continue/../../../plex/web/");
        Assert.Equal("/sso/plex/continue?rd=" + Uri.EscapeDataString("/sso/plex/continue/../../../plex/web/"), PathOf(lookalike));
    }

    private static async Task<HttpResponseMessage> OidcSignInAsync(OidcTestApp test, HttpClient client, string returnUrl = "/plex/web/")
    {
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize?rd=" + Uri.EscapeDataString(returnUrl), UriKind.Relative), Ct);
        var authorizeUrl = start.Headers.Location!;
        var code = test.Idp.Approve(authorizeUrl);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorizeUrl.Query)["state"].ToString();
        return await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={code}&state={state}", UriKind.Relative), Ct);
    }

    [Fact]
    public async Task A_user_deleted_while_plex_tv_is_asked_gets_no_token_stored()
    {
        await EnableAsync(true);
        var user = await Factory.AddUserAsync("plex-deleted-midway", GroupLevels.User);
        using var client = await Factory.SignedInClientAsync(user);
        using var link = await PostAsync(client, PlexSso.LinkPath);
        PlexTv.Approve(PlexTv.LastPinId, Token);
        PlexTv.DuringNextCheck(() => Factory.UpdateAsync(async db => await UserRules.DeleteAsync(db, (await db.Users.FindAsync([user.Id], Ct))!, Ct)));

        using var callback = await client.GetAsync(new Uri(PlexSso.CallbackPath, UriKind.Relative), Ct);

        Assert.StartsWith(AuthSetup.SignInPath, PathOf(callback), StringComparison.Ordinal);
        Assert.False(await HasTokenAsync(user.Id));
        Assert.False(await WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.UserId == user.Id && a.Action == "user.plex.link", Ct)));
    }

    [Theory]
    [InlineData("/sso/plex/continue", true)]
    [InlineData("/sso/plex/continue?rd=%2Fplex%2Fweb%2F", true)]
    [InlineData("/sso/plex/continue/../../../plex/web/", false)]
    [InlineData("/sso/plex/continue%2F..%2F..%2Fplex", false)]
    [InlineData("/sso/plex/continue/", false)]
    [InlineData("/sso/plex/continuex", false)]
    [InlineData("/signin/continue?rd=%2Fplex%2Fweb%2F", false)]
    public void Only_exactly_the_continue_page_is_exempt(string path, bool exempt) =>
        Assert.Equal(exempt, PlexSso.IsContinuePage(path));

    [Theory]
    [InlineData("/sso/plex/continue/../../../plex/web/")]
    [InlineData("/signin/continue?rd=%2Fplex%2Fweb%2F")]
    public async Task Return_urls_that_only_look_like_a_continue_page_still_go_through_it(string returnUrl)
    {
        await EnableAsync(true);
        var name = "plex-lookalike-" + Guid.NewGuid().ToString("N")[..8];
        var user = await AddPasswordUserAsync(name, "correct horse battery");
        await StoreTokenAsync(user.Id);
        using var client = Factory.AnonymousClient();

        using var signIn = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "?rd=" + Uri.EscapeDataString(returnUrl), "signin", ("Username", name), ("Password", "correct horse battery"));

        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        var location = PathOf(signIn);
        Assert.StartsWith(PlexSso.ContinuePath + "?rd=", location, StringComparison.Ordinal);
        Assert.True(PlexSso.IsContinuePage(location));
        Assert.Equal(Token, SigninFixture.FindCookie(signIn, "mpt")?.Value);
    }

    private static string PathOf(HttpResponseMessage response) =>
        response.Headers.Location is { IsAbsoluteUri: true, Host: "localhost" } local ? local.PathAndQuery : response.Headers.Location!.OriginalString;

    private static bool IsMptDeletion(string setCookie) =>
        setCookie.StartsWith("mpt=;", StringComparison.Ordinal) && setCookie.Contains("1970", StringComparison.Ordinal);

    [Fact]
    public async Task Signing_in_sets_mpt_only_while_plex_sso_is_on_and_signing_out_clears_it()
    {
        var linked = await AddPasswordUserAsync("plex-signin", "correct horse battery");
        await AddPasswordUserAsync("plex-nolink", "correct horse battery");
        await StoreTokenAsync(linked.Id);

        await EnableAsync(false);
        using (var off = await LoginAsync("plex-signin"))
        {
            Assert.Equal(HttpStatusCode.OK, off.Response.StatusCode);
            Assert.Null(SigninFixture.FindCookie(off.Response, "mpt"));
        }

        await EnableAsync(true);
        using (var none = await LoginAsync("plex-nolink"))
        {
            Assert.Equal(HttpStatusCode.OK, none.Response.StatusCode);
            Assert.Null(SigninFixture.FindCookie(none.Response, "mpt"));
        }

        using var on = await LoginAsync("plex-signin");
        Assert.Equal(Token, SigninFixture.FindCookie(on.Response, "mpt")?.Value);
        var cookie = Assert.Single(SigninFixture.SetCookies(on.Response), c => c.StartsWith("mpt=", StringComparison.Ordinal));
        Assert.DoesNotContain("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);

        using var signOut = await on.Client.GetAsync(new Uri("/test/signout", UriKind.Relative), Ct);
        Assert.Contains(SigninFixture.SetCookies(signOut), c => c.StartsWith("mpt=;", StringComparison.Ordinal) && c.Contains("1970", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_admins_switch_plex_sso_and_the_admin_page_shows_it()
    {
        var coAdmin = await CallerAsync(await Factory.AddUserAsync("plex-coadmin", GroupLevels.CoAdmin));
        var admin = await CallerAsync(await Factory.AddUserAsync("plex-admin", GroupLevels.Admin));
        await EnableAsync(false);

        Assert.Equal(PlexSsoAdmin.AdminOnly, await SaveAsync(coAdmin, true));
        Assert.False(await EnabledAsync());
        Assert.Null(await SaveAsync(admin, true));
        Assert.True(await EnabledAsync());
        Assert.True(await WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AnyAsync(a => a.UserId == admin.Id && a.Action == "sso.plex.update", Ct)));

        // A demoted admin's open page can't save any more.
        await Factory.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Ct));
        Assert.Equal(PlexSsoAdmin.AdminOnly, await SaveAsync(admin, false));
        Assert.True(await EnabledAsync());

        using var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("plex-page-admin", GroupLevels.Admin));
        using var page = await client.GetAsync(new Uri("/admin/sso/apps", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Sign people in to Plex Web with the Plex account they linked", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saving_the_switch_keeps_properties_it_does_not_know()
    {
        await Factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == PlexSsoSettings.Section).ExecuteDeleteAsync(Ct);
            db.Settings.Add(new SettingsSection { Name = PlexSsoSettings.Section, Json = """{"enabled":false,"futureOption":"kept"}""", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        Assert.Null(await SaveAsync(await CallerAsync(await Factory.AddUserAsync("plex-keeper", GroupLevels.Admin)), true));

        var json = await WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Settings.Where(x => x.Name == PlexSsoSettings.Section).Select(x => x.Json).SingleAsync(Ct));
        Assert.Contains("\"futureOption\":\"kept\"", json, StringComparison.Ordinal);
        Assert.Contains("\"enabled\":true", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deleting_a_user_removes_their_plex_token()
    {
        var user = await Factory.AddUserAsync("plex-deleted", GroupLevels.User);
        var neighbour = await Factory.AddUserAsync("plex-neighbour", GroupLevels.User);
        await StoreTokenAsync(user.Id);
        await StoreTokenAsync(neighbour.Id);

        await Factory.UpdateAsync(async db => await UserRules.DeleteAsync(db, (await db.Users.FindAsync([user.Id], Ct))!, Ct));

        Assert.False(await HasTokenAsync(user.Id));
        Assert.True(await HasTokenAsync(neighbour.Id));
    }

    [Fact]
    public void Only_url_safe_tokens_are_accepted()
    {
        Assert.True(PlexTvClient.IsTokenShaped(Token));
        Assert.False(PlexTvClient.IsTokenShaped("short"));
        Assert.False(PlexTvClient.IsTokenShaped("has space-0123456789"));
        Assert.False(PlexTvClient.IsTokenShaped("semi;colon-0123456789"));
        Assert.False(PlexTvClient.IsTokenShaped(null));
        Assert.False(PlexTvClient.IsTokenShaped(Token + "\n"));
    }

    [Fact]
    public async Task A_pin_code_or_token_with_a_trailing_newline_is_refused()
    {
        var answer = """{"id":7,"code":"abc123\n"}""";
        using var client = new HttpClient(new StubHandler(() => answer));
        PlexTvClient.Configure(client);
        var plex = new PlexTvClient(client);

        await Assert.ThrowsAsync<PlexTvException>(() => plex.CreatePinAsync("client-id", Ct));

        answer = $$"""{"id":7,"code":"abc123","authToken":"{{Token}}\n"}""";
        await Assert.ThrowsAsync<PlexTvException>(() => plex.CheckPinAsync("client-id", new PlexPin(7, "abc123"), Ct));
    }

    private sealed class StubHandler(Func<string> json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json(), System.Text.Encoding.UTF8, "application/json") });
    }

    private async Task EnableAsync(bool enabled) =>
        await WithScopeAsync(async s =>
        {
            var store = s.GetRequiredService<SettingsStore>();
            var settings = await store.GetAsync<PlexSsoSettings>(PlexSsoSettings.Section, Ct);
            settings.Enabled = enabled;
            await store.SaveAsync(PlexSsoSettings.Section, settings, Ct);
            return true;
        });

    private Task<bool> EnabledAsync() =>
        WithScopeAsync(async s => (await s.GetRequiredService<SettingsStore>().GetAsync<PlexSsoSettings>(PlexSsoSettings.Section, Ct)).Enabled);

    private async Task StoreTokenAsync(int userId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PlexSsoSettings.TokenSecretName(userId), Token, Ct);
    }

    private Task<bool> HasTokenAsync(int userId) =>
        WithScopeAsync(s => s.GetRequiredService<SecretStore>().ExistsAsync(PlexSsoSettings.TokenSecretName(userId), Ct));

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>Loads the account page for its antiforgery token, then posts it to <paramref name="path"/>.</summary>
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path)
    {
        var page = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        return await client.PostAsync(new Uri(path, UriKind.Relative), new FormUrlEncodedContent([AntiforgeryField(page)]), Ct);
    }

    private static KeyValuePair<string, string> AntiforgeryField(string html) =>
        new("__RequestVerificationToken", WebUtility.HtmlDecode(AntiforgeryToken().Match(html).Groups[1].Value));

    private static string AntiforgeryCookie(HttpResponseMessage response) =>
        SigninFixture.SetCookies(response).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));

    /// <summary>A new session for <paramref name="user"/>, as a <c>Cookie</c> header value.</summary>
    private async Task<string> SessionCookieAsync(User user)
    {
        using var client = Factory.AnonymousClient();
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        return SigninFixture.SetCookies(response).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal));
    }

    /// <summary>A request with exactly these cookies, without the client's cookie jar.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string cookies, KeyValuePair<string, string>? field = null)
    {
        using var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Add("Cookie", cookies);
        if (field is { } form)
        {
            request.Content = new FormUrlEncodedContent([form]);
        }

        return await client.SendAsync(request, Ct);
    }

    private async Task<User> AddPasswordUserAsync(string username, string password)
    {
        User user = null!;
        await Factory.UpdateAsync(async db =>
        {
            user = new User { Username = username, GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            user.PasswordHash = LocalPasswords.Hash(user, password);
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });
        return user;
    }

    private async Task<Login> LoginAsync(string username)
    {
        var client = Factory.AnonymousClient();
        var response = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", username), ("password", "correct horse battery"));
        return new Login(client, response);
    }

    private sealed record Login(HttpClient Client, HttpResponseMessage Response) : IDisposable
    {
        public void Dispose()
        {
            Response.Dispose();
            Client.Dispose();
        }
    }

    private async Task<CurrentUser> CallerAsync(User user)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        await Factory.UpdateAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    // The way AdminPage.ChangeAsync runs it: one write transaction, the caller re-read inside it.
    private Task<AdminError?> SaveAsync(CurrentUser caller, bool enabled) =>
        WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            var time = s.GetRequiredService<TimeProvider>();
            return await AdminWrite.RunAsync(db, async () =>
                await AdminPage.ResolveCallerAsync(db, caller, time.GetUtcNow().UtcDateTime, Ct) is { } current
                    ? await PlexSsoAdmin.SaveAsync(db, current, enabled, time, Ct)
                    : AdminError.NotAuthorized,
                Ct);
        });

    [GeneratedRegex("<script src=\"[^\"]*js/plex-sso[^\"]*\\.js\" data-plex-sso=\"1\"></script>")]
    private static partial Regex PlexBridgeScript();

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
