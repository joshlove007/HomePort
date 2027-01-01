using System.Net;
using System.Text.RegularExpressions;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Signing out covers HomePort and SHIP, and the next sign-in with SHIP shows who's signing in.</summary>
public sealed partial class ShipSignOutTests : IDisposable
{
    private const string SignedOut = "http://localhost/signed-out";
    private const string StillAtShip = "/signin?ended=ship";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData("ship", "")]
    // Set up by hand through another provider.
    [InlineData("keycloak", "SHIP")]
    public async Task Signing_out_goes_on_to_ship_without_anyone_turning_it_on(string provider, string name)
    {
        using var client = await SignedInAsync(provider, p => p.Name = name);

        var url = await SentToAsync(client);

        Assert.True(await RevokedAsync());
        Assert.Equal(FakeIdp.Issuer + "/logout", url.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal(SignedOut, query["post_logout_redirect_uri"].ToString());
        Assert.Equal(3, query["id_token_hint"].ToString().Split('.').Length);
    }

    [Fact]
    public async Task An_admin_who_turned_it_off_keeps_it_off()
    {
        using var client = await SignedInAsync(change: p => p.SignOutChosen = true);

        using var response = await SignOutAsync(client);

        Assert.Equal("/", response.Headers.Location!.OriginalString);
        Assert.Null((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).IdTokenHint);
    }

    [Theory]
    [InlineData("unknown return address")]
    [InlineData("somewhere else")]
    [InlineData("a page")]
    [InlineData("a page, from a newer SHIP")]
    [InlineData("down")]
    [InlineData("slow")]
    public async Task Nobody_is_sent_to_a_ship_that_wouldnt_send_them_back(string problem)
    {
        _test.Idp.Discovery["backchannel_logout_supported"] = problem == "a page, from a newer SHIP";
        using var client = await SignedInAsync();
        _test.Idp.EndSession = async (_, cancellationToken) =>
        {
            if (problem == "slow")
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return problem switch
            {
                "somewhere else" => Redirect(FakeIdp.Issuer + "/signin"),
                "a page" or "a page, from a newer SHIP" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Down for maintenance") },
                "down" => throw new HttpRequestException("No answer."),
                _ => new HttpResponseMessage(HttpStatusCode.BadRequest),
            };
        };

        using var response = await SignOutAsync(client);

        Assert.True(await RevokedAsync());
        Assert.Equal(StillAtShip, response.Headers.Location!.OriginalString);
        var page = await client.GetStringAsync(new Uri(StillAtShip, UriKind.Relative), Ct);
        Assert.Contains("you may still be signed in to SHIP", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"{FakeIdp.Issuer}\"", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_without_an_id_token_only_goes_to_a_ship_that_asks_there(bool newer)
    {
        using var client = await SignedInAsync();
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.IdTokenHint, (string?)null), Ct));
        _test.Idp.Discovery["backchannel_logout_supported"] = newer;
        // It's cached for an hour.
        ((MemoryCache)_test.App.Services.GetRequiredService<IMemoryCache>()).Clear();

        using var response = await SignOutAsync(client);

        Assert.True(await RevokedAsync());
        Assert.Equal(newer ? HttpStatusCode.OK : HttpStatusCode.Redirect, response.StatusCode);
        if (newer)
        {
            Assert.DoesNotContain("id_token_hint", Refresh().Match(await response.Content.ReadAsStringAsync(Ct)).Groups["url"].Value, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signing_out_from_the_lock_screen_ends_the_session_and_ships(bool pageFromBefore)
    {
        using var client = await SignedInAsync();
        using var open = await FormAsync(client);
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, true), Ct));
        if (pageFromBefore)
        {
            using var asked = await client.PostAsync(new Uri("/signout", UriKind.Relative), open, Ct);
            Assert.Equal("/signout", asked.Headers.Location!.OriginalString);
        }

        // Asking ends nothing, opens nothing and doesn't say whose session it is.
        var page = await client.GetStringAsync(new Uri("/signout", UriKind.Relative), Ct);
        Assert.Contains("HomePort is locked", page, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", page, StringComparison.OrdinalIgnoreCase);
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AllAsync(s => s.ScreenLocked && !s.Revoked, Ct)));

        var url = await SentToAsync(client);

        Assert.Equal(FakeIdp.Issuer + "/logout", url.GetLeftPart(UriPartial.Path));
        Assert.True(await RevokedAsync());
        Assert.Equal("alice", await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == "signout.oidc-provider").Select(a => a.Username).SingleAsync(Ct)));
        Assert.Equal("select_account", Prompt(await OidcTestApp.StartAsync(client, "ship")));
    }

    [Theory]
    [InlineData("sid-1", 0)]
    [InlineData("sid-unknown", 1)]
    public async Task Ships_answer_to_homeports_own_sign_out_isnt_in_the_audit_log(string sid, int entries)
    {
        using var client = await SignedInAsync();
        (await SignOutAsync(client)).Dispose();
        var token = _test.Idp.LogoutToken(new() { ["sid"] = sid, ["sub"] = "sub-alice", ["exp"] = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds() });

        using var response = await _test.Client().PostAsync(
            new Uri("/api/v2/oidc/ship/backchannel-logout", UriKind.Relative), new FormUrlEncodedContent([new("logout_token", token)]), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(entries, await _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == "signout.oidc-backchannel", Ct)));
    }

    [Fact]
    public async Task Inside_a_frame_the_sign_out_stays_in_homeport()
    {
        using var client = await SignedInAsync();
        client.DefaultRequestHeaders.Add("Sec-Fetch-Dest", "iframe");

        using var response = await SignOutAsync(client);

        Assert.True(await RevokedAsync());
        Assert.Equal(StillAtShip, response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("signed out", "select_account")]
    [InlineData("ended by an admin", "select_account")]
    [InlineData("ended, and its cookie gone too", "select_account")]
    [InlineData("from before the update", "select_account")]
    [InlineData("locked", "select_account")]
    [InlineData("timed out", null)]
    [InlineData("timed out, then signed out on a page left open", "select_account")]
    [InlineData("timed out, then the bar's sign-out link", "select_account")]
    public async Task The_next_sign_in_with_ship_shows_who_is_signing_in_unless_the_session_only_timed_out(string ended, string? prompt)
    {
        var cookies = new CookieContainer();
        using var client = await SignedInAsync(cookies: cookies);
        using var open = await FormAsync(client);
        switch (ended)
        {
            case "signed out":
                (await SignOutAsync(client)).Dispose();
                break;
            case "locked":
                await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, true), Ct));
                break;
            case "timed out":
                _test.Time.Offset = TimeSpan.FromDays(30);
                break;
            case "timed out, then signed out on a page left open":
                _test.Time.Offset = TimeSpan.FromDays(30);
                using (var late = await client.PostAsync(new Uri("/signout", UriKind.Relative), open, Ct))
                {
                    Assert.Equal(StillAtShip, late.Headers.Location!.OriginalString);
                }

                break;
            case "timed out, then the bar's sign-out link":
                _test.Time.Offset = TimeSpan.FromDays(30);
                using (var link = await client.GetAsync(new Uri("/signout", UriKind.Relative), Ct))
                {
                    Assert.EndsWith(StillAtShip, link.Headers.Location!.OriginalString, StringComparison.Ordinal);
                }

                break;
            default:
                await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
                break;
        }

        if (ended == "ended, and its cookie gone too")
        {
            Remove(cookies, AuthSetup.CookieName);
            Assert.Equal("select_account", Prompt(await OidcTestApp.StartAsync(client, "ship")));
            return;
        }

        if (ended == "from before the update")
        {
            Remove(cookies, OidcChooser.Cookie);
        }

        // The page that finds the session gone, as in a second tab.
        using var page = await client.GetAsync(new Uri("/signin", UriKind.Relative), Ct);
        if (ended == "from before the update")
        {
            Assert.Contains(page.Headers.GetValues("Set-Cookie"), c => c.StartsWith(OidcChooser.Cookie + "=1", StringComparison.Ordinal));
        }

        var again = await OidcTestApp.StartAsync(client, "ship");

        Assert.Equal(prompt, Prompt(again));
    }

    [Theory]
    [InlineData("a password session", true, "select_account")]
    [InlineData("from before the update", true, "select_account")]
    [InlineData("a password session", false, null)]
    [InlineData("from before the update", false, null)]
    public async Task Going_straight_to_ship_with_an_ended_session_and_no_note_of_it_shows_who_is_signing_in_too(string session, bool ended, string? prompt)
    {
        var cookies = new CookieContainer();
        await _test.ConfigureAsync("ship");
        using var client = session == "a password session"
            ? await _test.SignedInClientAsync(await _test.AddUserAsync("root", HomePort.Data.GroupLevels.Admin), cookies)
            : await SignedInAsync(cookies: cookies);
        if (session == "from before the update")
        {
            Remove(cookies, OidcChooser.Cookie);
        }

        Assert.Equal([AuthSetup.CookieName], cookies.GetAllCookies().Where(c => !c.Expired && (c.Name is AuthSetup.CookieName or OidcChooser.Cookie)).Select(c => c.Name));
        if (ended)
        {
            await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
        }
        else
        {
            _test.Time.Offset = TimeSpan.FromDays(30);
        }

        Assert.Equal(prompt, Prompt(await OidcTestApp.StartAsync(client, "ship")));
    }

    [Theory]
    [InlineData(false, StillAtShip, "select_account")]
    // An Admin turned signing out at SHIP off: no note, and SHIP still shows who's signing in.
    [InlineData(true, "/", "select_account")]
    public async Task Signing_out_of_a_password_session_says_ship_may_be_open_too(bool chosenOff, string landsOn, string prompt)
    {
        await _test.ConfigureAsync("ship", provider: p => p.SignOutChosen = chosenOff);
        using var client = await _test.SignedInClientAsync(await _test.AddUserAsync("root", HomePort.Data.GroupLevels.Admin));

        using var response = await SignOutAsync(client);

        Assert.Equal(landsOn, response.Headers.Location!.OriginalString);
        Assert.Equal(prompt, Prompt(await OidcTestApp.StartAsync(client, "ship")));
    }

    [Fact]
    public async Task A_new_browser_and_other_providers_are_asked_nothing_extra()
    {
        using var client = await SignedInAsync("keycloak");
        Assert.Null(Prompt(await OidcTestApp.StartAsync(client)));

        await _test.ConfigureAsync("ship");
        using var fresh = _test.Client();
        Assert.Null(Prompt(await OidcTestApp.StartAsync(fresh, "ship")));
    }

    [Theory]
    [InlineData("account_selection_required")]
    [InlineData("invalid_request")]
    public async Task An_older_ship_asks_for_the_password_instead_and_only_once(string error)
    {
        using var client = await SignedInAsync();
        (await SignOutAsync(client)).Dispose();

        using var retried = await AnswerAsync(client, await OidcTestApp.StartAsync(client, "ship"), error);
        Assert.Equal(HttpStatusCode.Redirect, retried.StatusCode);
        Assert.Equal("login", Prompt(retried.Headers.Location!));

        using var refused = await AnswerAsync(client, retried.Headers.Location!, error);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
    }

    [Theory]
    [InlineData("who's signing in", "select_account")]
    [InlineData("the password, as SHIP doesn't list the other page", "login")]
    [InlineData("the password, as SHIP refused the other page", "login")]
    [InlineData("nothing, as SHIP lists neither", null)]
    [InlineData("the second step", "login")]
    public async Task Cancelling_at_ship_ends_on_homeports_page_and_doesnt_go_back_by_itself(string asked, string? prompt)
    {
        if (asked.Contains("list", StringComparison.Ordinal))
        {
            _test.Idp.Discovery["prompt_values_supported"] = prompt is null ? new[] { "none" } : new[] { "none", "login" };
        }

        using var client = await SignedInAsync(global: s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, "ship"));
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
        Assert.Contains("data-auto-redirect", await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct), StringComparison.Ordinal);

        var authorize = await OidcTestApp.StartAsync(client, "ship");
        if (asked.Contains("refused", StringComparison.Ordinal))
        {
            using var retried = await AnswerAsync(client, authorize, "account_selection_required");
            authorize = retried.Headers.Location!;
        }
        else if (asked == "the second step")
        {
            await _test.ConfigureAsync("ship", s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, "ship"),
                p => (p.TrustProviderTwoFactor, p.TwoFactor, p.TwoFactorAcr) = (true, OidcProviderSettings.TwoFactorEveryone, "mfa"));
            _test.Idp.Claims["amr"] = new[] { "pwd" };
            using var password = await client.GetAsync(
                new Uri($"/api/v2/oidc/ship/callback?code={_test.Idp.Approve(authorize)}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);
            authorize = password.Headers.Location!;
        }

        Assert.Equal(prompt, Prompt(authorize));
        using var cancelled = await AnswerAsync(client, authorize, "access_denied");

        Assert.Contains(asked == "the second step" ? "SHIP didn't confirm one." : "Sign-in was cancelled or denied.", WebUtility.HtmlDecode(await cancelled.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.DoesNotContain("data-auto-redirect", await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.NotFound)]
    public async Task Ships_own_sign_out_ends_the_session_unless_an_admin_turned_that_off(bool chosenOff, HttpStatusCode status)
    {
        using var client = await SignedInAsync(change: p => p.BackChannelChosen = chosenOff);
        // As SHIP sends it.
        var token = _test.Idp.LogoutToken(new() { ["sid"] = "sid-1", ["sub"] = "sub-alice", ["exp"] = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds() });

        using var response = await _test.Client().PostAsync(
            new Uri("/api/v2/oidc/ship/backchannel-logout", UriKind.Relative), new FormUrlEncodedContent([new("logout_token", token)]), Ct);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(!chosenOff, await RevokedAsync());
    }

    private async Task<HttpClient> SignedInAsync(string provider = "ship", Action<OidcProviderSettings>? change = null, Action<OidcSettings>? global = null, CookieContainer? cookies = null)
    {
        await _test.ConfigureAsync(provider, global, change);
        _test.Idp.Discovery["end_session_endpoint"] = FakeIdp.Issuer + "/logout";
        _test.Idp.EndSession ??= (url, _) => Task.FromResult(Redirect(QueryHelpers.ParseQuery(url.Query)["post_logout_redirect_uri"].ToString()));
        _test.Idp.Claims["sid"] = "sid-1";
        var client = cookies is null ? _test.Client() : _test.Client(cookies);
        using var response = await _test.SignInAsync(client, provider);
        Assert.Equal("http://localhost/", response.Headers.Location?.ToString());
        return client;
    }

    private static void Remove(CookieContainer cookies, string name) => Assert.Single(cookies.GetAllCookies(), c => c.Name == name).Expired = true;

    private static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(to) } };

    private static async Task<HttpResponseMessage> SignOutAsync(HttpClient client)
    {
        using var form = await FormAsync(client);
        return await client.PostAsync(new Uri("/signout", UriKind.Relative), form, Ct);
    }

    private static async Task<FormUrlEncodedContent> FormAsync(HttpClient client)
    {
        var page = await client.GetStringAsync(new Uri("/signout", UriKind.Relative), Ct);
        return new FormUrlEncodedContent([new("__RequestVerificationToken", WebUtility.HtmlDecode(TokenInput().Match(page).Groups["value"].Value))]);
    }

    private static async Task<Uri> SentToAsync(HttpClient client)
    {
        using var response = await SignOutAsync(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new Uri(WebUtility.HtmlDecode(Refresh().Match(await response.Content.ReadAsStringAsync(Ct)).Groups["url"].Value));
    }

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient client, Uri asked, string error) =>
        client.GetAsync(new Uri($"/api/v2/oidc/ship/callback?error={error}&state={QueryHelpers.ParseQuery(asked.Query)["state"]}", UriKind.Relative), Ct);

    private static string? Prompt(Uri authorize) => QueryHelpers.ParseQuery(authorize.Query).TryGetValue("prompt", out var prompt) ? prompt.ToString() : null;

    private Task<bool> RevokedAsync() => _test.WithDbAsync(db => db.Sessions.AllAsync(s => s.Revoked, Ct));

    [GeneratedRegex("""<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex TokenInput();

    [GeneratedRegex("""<meta http-equiv="refresh" content="0;url=(?<url>[^"]+)" />""")]
    private static partial Regex Refresh();
}
