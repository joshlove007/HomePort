using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Linking a sign-in on the account page, and confirming it's you for that, while HomePort follows SHIP and while it doesn't.</summary>
public sealed partial class ShipModeTests
{
    private const string LinkPage = "/account/security?signin=link&provider=ship";

    /// <summary>Everything in the profile's form is SHIP's or takes a HomePort password, so there's no form, and a name stands there once.</summary>
    [Fact]
    public async Task The_profile_has_no_form_for_somebody_from_ship()
    {
        var page = new Uri("/account", UriKind.Relative);
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.DisplayName, u.Email, u.PrincipalName, u.OtherEmails) = ("Alex Baker", "alex@example.com", "alex@corp.example", "alex.home@example.test"));
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on: false);
        var before = await client.GetStringAsync(page, Ct);
        Assert.Contains("id=\"profile-other-emails\"", before, StringComparison.Ordinal);

        await SetAsync(on: true);
        var html = await client.GetStringAsync(page, Ct);
        Assert.DoesNotContain("profile-details", html, StringComparison.Ordinal);
        Assert.Contains("id=\"profile-name\"", html, StringComparison.Ordinal);
        Assert.Contains("alex@example.com", html, StringComparison.Ordinal);

        // A page that was still open from before changes nothing.
        using var saved = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, before, "profile-details", ("DisplayName", "Somebody"), ("PrincipalName", ""), ("OtherEmails", ""));
        Assert.Equal(HttpStatusCode.BadRequest, saved.StatusCode);
        var after = await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id, Ct));
        Assert.Equal(("Alex Baker", "alex@corp.example", "alex.home@example.test"), (after.DisplayName, after.PrincipalName, after.OtherEmails));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_sign_in_with_the_followed_ship_confirms_a_link_while_its_on(bool on)
    {
        var user = await AddWithBothLinksAsync(GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on);

        var offer = await OfferAsync(user);
        Assert.Equal((!on, false, false), (offer.Password, offer.SecondStep, offer.Confirmed));
        Assert.Equal(on ? [OidcPresets.Ship] : [OidcPresets.Ship, "keycloak"], offer.Providers.Select(p => p.Id).OrderDescending());

        // A right password that's posted anyway.
        using var posted = await PostLinkAsync(client, AccountLinkEndpoints.UnlinkPath, "keycloak", Password);
        Assert.Contains(on ? "signin=unlink" : "signin=unlinked", posted.Headers.Location!.OriginalString.Split('&')[0], StringComparison.Ordinal);
        Assert.Equal(on ? 2 : 1, await _test.WithDbAsync(db => db.ExternalLogins.CountAsync(Ct)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_confirmation_from_before_with_another_provider_or_a_new_session_doesnt_count_once_its_on(bool on)
    {
        var user = await AddWithBothLinksAsync(GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on: false);
        var session = await _test.WithDbAsync(db => db.Sessions.Select(s => s.Id).SingleAsync(Ct));
        Confirmed.WithProvider(_test.App.Services, session, user.SecurityStamp, "keycloak", OtherShip, forOwn: true);
        Assert.True((await OfferAsync(user)).Confirmed);

        await SetAsync(on);
        Assert.Equal(!on, (await OfferAsync(user)).Confirmed);
        Confirmed.WithProvider(_test.App.Services, session, user.SecurityStamp, OidcPresets.Ship, FakeIdp.Issuer, forOwn: true);
        Assert.True((await OfferAsync(user)).Confirmed);

        // Nothing to confirm with, so it's about having just signed in, and with what.
        var fresh = await _test.AddUserAsync("fresh", GroupLevels.User);
        using var other = await _test.SignedInClientAsync(fresh);
        Assert.Equal(!on, (await OfferAsync(fresh)).Confirmed);
        await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == fresh.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Method, OidcSessionInfo.MethodFor(OidcPresets.Ship)), Ct));
        Assert.True((await OfferAsync(fresh)).Confirmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_account_page_only_offers_the_followed_ship_while_its_on(bool on)
    {
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await StartWithOtherAsync();
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on);

        var page = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        Assert.Contains("signin=link&amp;provider=ship", page, StringComparison.Ordinal);
        Assert.Equal(!on, page.Contains("signin=link&amp;provider=keycloak", StringComparison.Ordinal));
        using var posted = await PostLinkAsync(client, AccountLinkEndpoints.LinkPath, "keycloak", Password);
        Assert.Equal(on, posted.Headers.Location?.OriginalString.Contains("signin=unavailable", StringComparison.Ordinal) == true);
        Assert.Equal(on, (await client.GetStringAsync(new Uri("/account/security?signin=link&provider=keycloak", UriKind.Relative), Ct)).Contains("only that SHIP can be linked", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_local_account_confirms_and_links_as_ever(bool on)
    {
        var user = await _test.AddUserAsync("rescue", GroupLevels.Admin, change: u => (u.IsLocalAccount, u.PasswordHash) = (true, UserRules.HashPassword(u, Password)));
        await StartWithOtherAsync();
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on);

        Assert.True((await OfferAsync(user)).Password);
        Assert.DoesNotContain("signin=link", await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("before the answer", false)]
    [InlineData("before saving", false)]
    [InlineData("never", true)]
    public async Task A_link_to_somebody_elses_ship_account_is_refused_whenever_its_turned_on(string turnedOn, bool linked)
    {
        var zed = Ship.Person("zed");
        await _test.AddUserAsync("zed", GroupLevels.User, change: u => u.DirectoryObjectId = zed);
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await StartAsync();
        await SetAsync(on: false);
        _test.Idp.Claims = FakeIdp.Person(zed.ToString(), "zed", null);
        using var client = await _test.SignedInClientAsync(user);
        using var posted = await PostLinkAsync(client, AccountLinkEndpoints.LinkPath, OidcPresets.Ship, Password);
        var next = WebUtility.HtmlDecode(GoesOn().Match(await posted.Content.ReadAsStringAsync(Ct)).Groups[1].Value);
        using var start = await client.GetAsync(new Uri(next, UriKind.Relative), Ct);
        var authorize = start.Headers.Location!;

        await SetAsync(on: turnedOn == "before the answer");
        using var answer = await client.GetAsync(Callback(OidcPresets.Ship, authorize), Ct);
        Assert.Equal(turnedOn != "before the answer", answer.StatusCode == HttpStatusCode.Redirect);
        if (answer.Headers.Location is { } review)
        {
            await SetAsync(on: turnedOn == "before saving");
            var ticket = QueryHelpers.ParseQuery(review.OriginalString.Split('?', '#')[1])["ticket"].ToString();
            using var saved = await client.PostAsync(new Uri(AccountLinkEndpoints.SavePath, UriKind.Relative),
                new FormUrlEncodedContent([new("__RequestVerificationToken", await FormTokenAsync(client)), new("ticket", ticket)]), Ct);
            Assert.Equal(linked, saved.StatusCode == HttpStatusCode.Redirect);
        }

        Assert.Equal(linked ? 1 : 0, await _test.WithDbAsync(db => db.ExternalLogins.CountAsync(l => l.UserId == user.Id, Ct)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_after_ship_refused_to_ask_which_account_isnt_a_missing_second_step(bool on)
    {
        // Following SHIP, only the Local account still has a password, and it links nothing: a fresh sign-in at SHIP confirms.
        var user = await AddWithBothLinksAsync(GroupLevels.User);
        await _test.WithDbAsync(db => db.ExternalLogins.Where(l => l.Provider == (on ? "keycloak" : OidcPresets.Ship)).ExecuteDeleteAsync(Ct));
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on);
        if (on)
        {
            Assert.Null(await ConfirmLinkAsync(client, OidcPresets.Ship, proves: true));
        }

        using var posted = await PostLinkAsync(client, AccountLinkEndpoints.LinkPath, OidcPresets.Ship, Password);
        var next = WebUtility.HtmlDecode(GoesOn().Match(await posted.Content.ReadAsStringAsync(Ct)).Groups[1].Value);
        using var start = await client.GetAsync(new Uri(next, UriKind.Relative), Ct);
        using var retried = await client.GetAsync(Failed(start.Headers.Location!, "account_selection_required"), Ct);
        using var cancelled = await client.GetAsync(Failed(retried.Headers.Location!, "access_denied"), Ct);

        var page = await cancelled.Content.ReadAsStringAsync(Ct);
        Assert.Contains("/account/security#sign-ins", page, StringComparison.Ordinal);
        Assert.DoesNotContain("second step", page, StringComparison.OrdinalIgnoreCase);

        static Uri Failed(Uri authorize, string error) =>
            new($"/api/v2/oidc/ship/callback?error={error}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative);
    }

    [Theory]
    [InlineData(true, false, "mfa")]
    [InlineData(true, true, null)]
    [InlineData(false, false, "unavailable")]
    public async Task An_admins_ship_sign_in_needs_its_second_step_for_a_link_whatever_the_switch_says_while_its_on(bool on, bool proves, string? result)
    {
        // While it's off, only the other provider's second step is trusted, so SHIP isn't even asked.
        var user = await AddWithBothLinksAsync(GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on);

        Assert.Equal(result, await ConfirmLinkAsync(client, OidcPresets.Ship, proves));
        Assert.Equal(result is null, (await OfferAsync(user)).Confirmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_providers_answer_doesnt_confirm_a_link_once_its_on(bool on)
    {
        // Here the provider that answers isn't the SHIP that's followed.
        var user = await AddWithBothLinksAsync(GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on: false);

        Assert.Equal(on ? "unavailable" : null, await ConfirmLinkAsync(client, OidcPresets.Ship, proves: false, () => SetAsync(on, OtherShip)));
        await SetAsync(on: false);
        Assert.Equal(!on, (await OfferAsync(user)).Confirmed);
    }

    [Theory]
    [InlineData("ship", true)]
    [InlineData("keycloak", false)]
    public async Task The_link_that_gets_someone_in_cant_be_unlinked_while_its_on(string provider, bool last)
    {
        // The other link and the password don't get anybody in then.
        var user = await AddWithBothLinksAsync(GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);
        await _test.WithDbAsync(db => db.ShipAccounts.Where(a => a.UserId == user.Id).ExecuteDeleteAsync(Ct));
        Assert.Null(await ConfirmLinkAsync(client, OidcPresets.Ship, proves: false));

        using var posted = await PostLinkAsync(client, AccountLinkEndpoints.UnlinkPath, provider, string.Empty);

        Assert.Contains(last ? "signin=last&" : "signin=unlinked&", posted.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(last ? 2 : 1, await _test.WithDbAsync(db => db.ExternalLogins.CountAsync(Ct)));
        if (last)
        {
            var page = WebUtility.HtmlDecode(await client.GetStringAsync(posted.Headers.Location, Ct));
            Assert.Contains("without this link you couldn't get in right now", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Set a password or link another", page, StringComparison.Ordinal);
        }
    }

    // SHIP at the test's provider and Keycloak at another address, both linked since yesterday, and a password.
    private async Task<User> AddWithBothLinksAsync(int group)
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", group, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await StartWithOtherAsync();
        await LinkAsync(user.Id, id);
        await LinkAsync(user.Id, id, "keycloak", OtherShip);
        await _test.WithDbAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct));
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        return user;
    }

    private async Task StartWithOtherAsync()
    {
        // Without anybody, SHIP's answer isn't taken.
        Ship.Person("robin");
        await StartAsync(p => p.TrustProviderTwoFactor = false);
        _test.Idp.Others.Add(OtherShip);
        await _test.ConfigureAsync("keycloak", provider: p => p.DiscoveryUrl = OtherShip + "/.well-known/openid-configuration");
    }

    private async Task<SignInProofOffer> OfferAsync(User user)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var session = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct);
        return await SignInProof.OfferAsync(scope.ServiceProvider, new CurrentUser(user.Id, user.Username, user.GroupId, session), Ct);
    }

    // "Confirm with ..." on the account page, and what it comes back with.
    private async Task<string?> ConfirmLinkAsync(HttpClient client, string provider, bool proves, Func<Task>? before = null)
    {
        using var start = await client.GetAsync(new Uri($"/oidc/{provider}/confirm?rd={Uri.EscapeDataString(LinkPage)}&signins=1", UriKind.Relative), Ct);
        var authorize = start.Headers.Location!;
        if (!authorize.IsAbsoluteUri)
        {
            return ResultOf(authorize);
        }

        Assert.StartsWith(FakeIdp.Issuer, authorize.OriginalString, StringComparison.Ordinal);
        _test.Idp.Claims["amr"] = proves ? new[] { "pwd", "mfa" } : ["pwd"];
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        if (before is not null)
        {
            await before();
        }

        using var back = await client.GetAsync(Callback(provider, authorize), Ct);
        return ResultOf(back.Headers.Location!);
    }

    private static string? ResultOf(Uri page) =>
        QueryHelpers.ParseQuery(page.OriginalString.Split('?', '#')[1]).TryGetValue(OidcConfirm.ResultParameter, out var result) ? result.ToString() : null;

    private Uri Callback(string provider, Uri authorize) =>
        new($"/api/v2/oidc/{provider}/callback?code={_test.Idp.Approve(authorize)}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative);

    private static async Task<HttpResponseMessage> PostLinkAsync(HttpClient client, string path, string provider, string password) =>
        await client.PostAsync(new Uri(path, UriKind.Relative), new FormUrlEncodedContent(
            [new("__RequestVerificationToken", await FormTokenAsync(client)), new("provider", provider), new("password", password)]), Ct);

    private static async Task<string> FormTokenAsync(HttpClient client) =>
        WebUtility.HtmlDecode(FormToken().Match(await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct)).Groups[1].Value);

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex FormToken();

    [GeneratedRegex("http-equiv=\"refresh\" content=\"0;url=([^\"]+)\"")]
    private static partial Regex GoesOn();
}
