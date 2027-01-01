using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Mail;
using HomePort.Web.SelfService;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Oidc;

/// <summary>Rules a later check would mostly make up for, each where only that rule decides.</summary>
public sealed partial class ShipModeTests
{
    private const string MfaAcr = "mfa";

    // By itself, so "Always open SHIP inside HomePort" doesn't send them back.
    private const string SecurityPage = FakeIdp.Issuer + "/me?dock_standalone=1#authenticator";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ship_is_asked_for_the_second_step_whatever_the_providers_switch_says(bool trusted)
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync(p => (p.TrustProviderTwoFactor, p.TwoFactor, p.TwoFactorAcr) = (trusted, OidcProviderSettings.TwoFactorAdmins, MfaAcr));
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();

        using var first = await _test.SignInAsync(client, OidcPresets.Ship);
        Assert.Equal(MfaAcr, QueryHelpers.ParseQuery(first.Headers.Location!.Query)["acr_values"].ToString());

        // Still only a password: refused, and the words don't send them to another way in, because there is none.
        using var second = await BackAsync(client, first.Headers.Location);
        var page = WebUtility.HtmlDecode(await second.Content.ReadAsStringAsync(Ct));
        Assert.Contains("Set it up in SHIP", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"{SecurityPage}\" target=\"_blank\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Sign in another way", page, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));

        using var again = await _test.SignInAsync(client, OidcPresets.Ship);
        _test.Idp.Claims["acr"] = MfaAcr;
        using var done = await BackAsync(client, again.Headers.Location!);
        Assert.Equal(OidcAssurance.ByProvider, await _test.WithDbAsync(db => db.Sessions.Select(s => s.SecondFactor).SingleAsync(Ct)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Whoever_has_a_homeport_code_is_asked_for_it_and_not_sent_back_to_ship(bool trusted)
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        var secret = Totp.NewSecret();
        await SetSecretAsync(PasswordSignIn.TotpSecretName(user.Id), secret);
        await StartAsync(p => (p.TrustProviderTwoFactor, p.TwoFactor) = (trusted, OidcProviderSettings.TwoFactorAdmins));
        _test.Idp.Discovery["acr_values_supported"] = new[] { "mfa", "pwd" };
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();
        var authorize = await OidcTestApp.StartAsync(client, OidcPresets.Ship);
        var answer = new Uri($"/api/v2/oidc/ship/callback?code={_test.Idp.Approve(authorize)}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative);

        using var first = await client.GetAsync(answer, Ct);
        Assert.Contains($"{OidcTwoStep.QueryFlag}=1", first.Headers.Location!.OriginalString, StringComparison.Ordinal);

        var page = new Uri(first.Headers.Location.OriginalString, UriKind.Relative);
        async Task PostAsync(string code)
        {
            var html = await client.GetStringAsync(page, Ct);
            var key = System.Text.RegularExpressions.Regex.Match(html, "name=\"PendingKey\" value=\"([^\"]+)\"").Groups[1].Value;
            using var posted = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa", ("PendingKey", key), ("Code", code));
        }

        var step = Totp.StepAt(_test.Time.GetUtcNow());
        var accepted = Enumerable.Range(-3, 7).Select(offset => Totp.Code(secret, step + offset)).ToHashSet();
        await PostAsync(Enumerable.Range(0, 1000).Select(n => n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).First(c => !accepted.Contains(c)));
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));

        await PostAsync(Totp.Code(secret, step));
        Assert.Equal((OidcAssurance.ByHomePort, "oidc:ship"), await _test.WithDbAsync(db => db.Sessions.Select(s => new ValueTuple<string?, string?>(s.SecondFactor, s.Method)).SingleAsync(Ct)));

        // SHIP's answer is used up.
        using var again = await client.GetAsync(answer, Ct);
        Assert.DoesNotContain(OidcTwoStep.QueryFlag, again.Headers.Location?.OriginalString ?? "", StringComparison.Ordinal);
        Assert.Equal(1, await _test.WithDbAsync(db => db.Sessions.CountAsync(Ct)));
    }

    // Signed in at SHIP with a password only, so HomePort asks for the code.
    private async Task<(User User, string Secret)> AtTheCodeAsync(HttpClient client, string name = "alex")
    {
        var id = Ship.Person(name);
        var user = await _test.AddUserAsync(name, GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        var secret = Totp.NewSecret();
        await SetSecretAsync(PasswordSignIn.TotpSecretName(user.Id), secret);
        await StartAsync(p => p.TwoFactor = OidcProviderSettings.TwoFactorAdmins);
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), name, null);
        await PasswordOnlyAsync(client);
        return (user, secret);
    }

    private async Task PasswordOnlyAsync(HttpClient client)
    {
        _test.Idp.Claims.Remove("acr");
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var response = await _test.SignInAsync(client, OidcPresets.Ship);
        Assert.Contains($"{OidcTwoStep.QueryFlag}=1", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    private static readonly Uri CodePage = new($"/signin?{OidcTwoStep.QueryFlag}=1", UriKind.Relative);

    private static async Task<Uri> AskShipInsteadAsync(HttpClient client)
    {
        Assert.Contains($"href=\"{OidcShipStep.Path}\"", await client.GetStringAsync(CodePage, Ct), StringComparison.Ordinal);
        using var start = await client.GetAsync(new Uri(OidcShipStep.Path, UriKind.Relative), Ct);
        return start.Headers.Location!;
    }

    [Fact]
    public async Task Ships_second_step_can_stand_in_for_a_lost_homeport_code()
    {
        using var client = _test.Client();
        var (user, _) = await AtTheCodeAsync(client);

        var authorize = await AskShipInsteadAsync(client);
        var asked = QueryHelpers.ParseQuery(authorize.Query);
        Assert.Equal(("mfa", "login", "0"), (asked["acr_values"].ToString(), asked["prompt"].ToString(), asked["max_age"].ToString()));
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));

        _test.Idp.Claims["acr"] = "mfa";
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        using var done = await BackAsync(client, authorize);

        Assert.Equal((user.Id, OidcAssurance.ByProvider), await _test.WithDbAsync(db => db.Sessions.Select(s => new ValueTuple<int, string?>(s.UserId, s.SecondFactor)).SingleAsync(Ct)));
        // The code step that waited is over.
        Assert.Equal(0, _test.App.Services.GetRequiredService<TwoFactorPending>().Count);
    }

    [Theory]
    [InlineData("password only")]
    [InlineData("somebody else")]
    [InlineData("an older sign-in")]
    [InlineData("no sign-in time")]
    [InlineData("a sign-in in the future")]
    [InlineData("a clock that's behind")]
    [InlineData("SHIP says no")]
    [InlineData("turned off meanwhile")]
    public async Task Without_ships_proof_for_the_same_person_the_code_is_still_needed(string answer)
    {
        var other = Ship.Person("sam");
        await _test.AddUserAsync("sam", GroupLevels.Admin, change: u => u.DirectoryObjectId = other);
        using var client = _test.Client();
        var (_, secret) = await AtTheCodeAsync(client);
        var authorize = await AskShipInsteadAsync(client);
        if (answer == "somebody else")
        {
            _test.Idp.Claims = FakeIdp.Person(other.ToString(), "sam", null);
        }

        if (answer != "password only")
        {
            _test.Idp.Claims["acr"] = "mfa";
        }

        if (answer != "no sign-in time")
        {
            _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        }

        if (answer == "an older sign-in")
        {
            _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddMinutes(-10).ToUnixTimeSeconds();
        }

        if (answer == "a sign-in in the future")
        {
            _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddSeconds(90).ToUnixTimeSeconds();
        }

        if (answer == "a clock that's behind")
        {
            _test.Idp.Clock = TimeSpan.FromMinutes(-5);
            _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddMinutes(-5).AddSeconds(-1).ToUnixTimeSeconds();
        }

        if (answer == "turned off meanwhile")
        {
            await SetAsync(on: false);
        }

        using var back = answer == "SHIP says no" ? await DeniedAsync(client, authorize, "Set up <two-step> first.") : await BackAsync(client, authorize);

        // A page, not a trip back to SHIP or to the code.
        Assert.Null(back.Headers.Location);
        var raw = await back.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("<two-step>", raw, StringComparison.Ordinal);
        var page = WebUtility.HtmlDecode(raw);
        Assert.Contains("recovery codes", page, StringComparison.Ordinal);
        Assert.Contains("the Local account", page, StringComparison.Ordinal);
        OidcTimeFault? fault = answer switch
        {
            "a sign-in in the future" => OidcTimeFault.ClockAhead,
            "a clock that's behind" => OidcTimeFault.ClockBehind,
            _ => null,
        };
        var clock = fault is not null;
        var note = OidcSignInTimes.AuditNote(fault) ?? "clock";
        Assert.Equal(clock, page.Contains("check the clock on both servers", StringComparison.Ordinal));
        Assert.Equal(fault, await TimeFaultAsync());
        Assert.Equal(clock, await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "signin.oidc-refused" && a.Detail!.Contains(note), Ct)));
        // SHIP's reason came in the address, so it stays off the page.
        Assert.DoesNotContain("two-step", page, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
        if (answer == "turned off meanwhile")
        {
            return;
        }

        // The code step still waits, and takes the code.
        await PostCodeAsync(client, Totp.Code(secret, Totp.StepAt(_test.Time.GetUtcNow())));
        Assert.Equal(OidcAssurance.ByHomePort, await _test.WithDbAsync(db => db.Sessions.Select(s => s.SecondFactor).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_ship_that_cant_be_asked_says_whats_left()
    {
        using var client = _test.Client();
        _test.Idp.Discovery["acr_values_supported"] = new[] { "pwd" };
        await AtTheCodeAsync(client);
        using var response = await client.GetAsync(new Uri(OidcShipStep.Path, UriKind.Relative), Ct);
        Assert.Null(response.Headers.Location);
        Assert.Contains("Updating SHIP", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Nobody waiting for a code: there's nothing to stand in for.
        using var stranger = _test.Client();
        using var none = await stranger.GetAsync(new Uri(OidcShipStep.Path, UriKind.Relative), Ct);
        Assert.Equal("/signin", none.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_ship_down_the_button_says_whats_left_instead_of_going_there(bool hangs)
    {
        using var client = _test.Client();
        await AtTheCodeAsync(client);
        (_test.Idp.DiscoveryDown, _test.Idp.DiscoveryHangs) = (!hangs, hangs);

        using var response = await client.GetAsync(new Uri(OidcShipStep.Path, UriKind.Relative), Ct);

        await SaysWhatsLeftAsync(response, "SHIP can't be reached", "Back to the code");
    }

    [Theory]
    [InlineData("down", "SHIP can't be reached", "Back to the code")]
    [InlineData("unknown", "Check that you chose your own account", "Back to the code")]
    [InlineData("late", "longer than 10 minutes", "Sign in again")]
    public async Task Whatever_goes_wrong_on_the_way_back_says_whats_left(string problem, string says, string button)
    {
        using var client = _test.Client();
        await AtTheCodeAsync(client);
        var authorize = await AskShipInsteadAsync(client);
        _test.Idp.Claims = FakeIdp.Person(Guid.NewGuid().ToString(), "nobody", null);
        _test.Idp.Claims["acr"] = "mfa";
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        if (problem == "down")
        {
            _test.Idp.TokenError = (HttpStatusCode.ServiceUnavailable, "{}");
        }

        if (problem == "late")
        {
            _test.Time.Offset += TimeSpan.FromMinutes(11);
        }

        using var response = await BackAsync(client, authorize);

        await SaysWhatsLeftAsync(response, says, button);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
    }

    private static async Task SaysWhatsLeftAsync(HttpResponseMessage response, string says, string button)
    {
        Assert.Null(response.Headers.Location);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        Assert.Contains(says, page, StringComparison.Ordinal);
        Assert.Contains("recovery codes", page, StringComparison.Ordinal);
        Assert.Contains(button, page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Going_through_ship_gives_no_new_tries_for_wrong_codes()
    {
        using var client = _test.Client();
        var (_, secret) = await AtTheCodeAsync(client);
        for (var i = 0; i < 4; i++)
        {
            await PostCodeAsync(client, WrongCode(secret));
        }

        var authorize = await AskShipInsteadAsync(client);
        _test.Idp.Claims["acr"] = "mfa";
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        using (await BackAsync(client, authorize))
        {
        }

        Assert.Equal(1, await _test.WithDbAsync(db => db.Sessions.CountAsync(Ct)));

        using var again = _test.Client();
        await PasswordOnlyAsync(again);
        Assert.Contains("Too many attempts", await PostCodeAsync(again, WrongCode(secret)), StringComparison.Ordinal);
    }

    private string WrongCode(string secret)
    {
        var step = Totp.StepAt(_test.Time.GetUtcNow());
        var accepted = Enumerable.Range(-3, 7).Select(offset => Totp.Code(secret, step + offset)).ToHashSet();
        return Enumerable.Range(0, 1000).Select(n => n.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).First(c => !accepted.Contains(c));
    }

    private static async Task<string> PostCodeAsync(HttpClient client, string code)
    {
        var html = await client.GetStringAsync(CodePage, Ct);
        var key = System.Text.RegularExpressions.Regex.Match(html, "name=\"PendingKey\" value=\"([^\"]+)\"").Groups[1].Value;
        using var posted = await SigninFixture.PostFormAsync(client, "203.0.113.7", CodePage, html, "signin-2fa", ("PendingKey", key), ("Code", code));
        return await posted.Content.ReadAsStringAsync(Ct);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData("urn:example:wrong", true)]
    [InlineData("urn:example:wrong", false)]
    [InlineData("mfa", true)]
    [InlineData("mfa", false)]
    public async Task Ship_is_asked_in_its_own_word_whatever_the_setting_says(string saved, bool lists)
    {
        // They already have a second step at SHIP, which only wasn't asked for it: nobody tells them to set one up.
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync(p => (p.TrustProviderTwoFactor, p.TwoFactor, p.TwoFactorAcr) = (false, OidcProviderSettings.TwoFactorAdmins, saved));
        if (lists)
        {
            _test.Idp.Discovery["acr_values_supported"] = new[] { "mfa", "pwd" };
        }

        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();

        using var first = await _test.SignInAsync(client, OidcPresets.Ship);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("mfa", QueryHelpers.ParseQuery(first.Headers.Location!.Query)["acr_values"].ToString());

        _test.Idp.Claims["acr"] = "mfa";
        using var done = await BackAsync(client, first.Headers.Location);
        Assert.Equal(OidcAssurance.ByProvider, await _test.WithDbAsync(db => db.Sessions.Select(s => s.SecondFactor).SingleAsync(Ct)));

        // The provider itself stays as it was saved.
        var provider = await _test.WithDbAsync(db => new SettingsStore(db, _test.Time).GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(OidcPresets.Ship), Ct));
        Assert.Equal(saved, provider.TwoFactorAcr);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("urn:example:other", "urn:example:other")]
    [InlineData("mfa", "mfa")]
    public async Task While_its_off_ship_is_asked_as_the_setting_says(string saved, string? asked)
    {
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => (p.TrustProviderTwoFactor, p.TwoFactor, p.TwoFactorAcr) = (true, OidcProviderSettings.TwoFactorEveryone, saved));
        _test.Idp.Claims = FakeIdp.Person(Guid.NewGuid().ToString(), "sam", null);
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client, OidcPresets.Ship);

        Assert.Equal(asked, response.Headers.Location is { } again ? QueryHelpers.ParseQuery(again.Query)["acr_values"].ToString() : null);
    }

    [Theory]
    [InlineData("Set up two-step sign-in <first>.")]
    [InlineData(null)]
    public async Task Somebody_without_a_second_step_in_ship_is_told_what_to_do(string? reason)
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync(p => (p.TrustProviderTwoFactor, p.TwoFactor) = (true, OidcProviderSettings.TwoFactorAdmins));
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();
        using var first = await _test.SignInAsync(client, OidcPresets.Ship);

        using var denied = await DeniedAsync(client, first.Headers.Location!, reason);

        var raw = await denied.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("<first>", raw, StringComparison.Ordinal);
        var page = WebUtility.HtmlDecode(raw);
        Assert.Contains("Set up an authenticator app in SHIP", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<first>", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"{SecurityPage}\" target=\"_blank\"", page, StringComparison.Ordinal);
        // And back in afterwards, straight from the same page.
        var again = SignInAgain().Match(page);
        Assert.True(again.Success);
        using var restarted = await client.GetAsync(new Uri(again.Groups["url"].Value, UriKind.Relative), Ct);
        Assert.StartsWith(FakeIdp.Issuer, restarted.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));

        // Cancelling an ordinary sign-in still says just that.
        using var cancelled = await DeniedAsync(client, await OidcTestApp.StartAsync(client, OidcPresets.Ship), null);
        Assert.Contains("cancelled or denied", await cancelled.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("They have none.", "confirm=mfa")]
    [InlineData(null, "confirm=cancelled")]
    public async Task Confirming_asks_ship_in_its_own_word_too(string? reason, string result)
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync(p => (p.TrustProviderTwoFactor, p.TwoFactorAcr) = (false, "urn:example:wrong"));
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        using var client = _test.Client();
        using (await _test.SignInAsync(client, OidcPresets.Ship))
        {
        }

        await _test.WithDbAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct));
        await _test.WithDbAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct));

        async Task<Uri> StartConfirmAsync()
        {
            using var start = await client.GetAsync(new Uri("/oidc/ship/confirm?rd=%2Fadmin%2Fusers", UriKind.Relative), Ct);
            Assert.Equal("mfa", QueryHelpers.ParseQuery(start.Headers.Location!.Query)["acr_values"].ToString());
            return start.Headers.Location;
        }

        using var down = await ErrorAsync(client, await StartConfirmAsync(), "temporarily_unavailable");
        Assert.Contains("confirm=down", down.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Contains(_test.Logs.Entries, entry => entry.Category.EndsWith(nameof(OidcConfirm), StringComparison.Ordinal) && entry.Message.Contains("(The provider sent: temporarily_unavailable", StringComparison.Ordinal));

        // Nobody cancelled this one.
        using var refused = await ErrorAsync(client, await StartConfirmAsync(), "invalid_client");
        Assert.Contains("confirm=failed", refused.Headers.Location!.OriginalString, StringComparison.Ordinal);

        _test.Idp.TokenError = (HttpStatusCode.ServiceUnavailable, "oops");
        using var later = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=down", later.Headers.Location!.OriginalString, StringComparison.Ordinal);
        _test.Idp.TokenError = null;

        using var denied = await DeniedAsync(client, await StartConfirmAsync(), reason);
        Assert.Contains(result, denied.Headers.Location!.OriginalString, StringComparison.Ordinal);

        // SHIP always says when they signed in, so an answer that doesn't confirms nothing.
        _test.Idp.Claims["acr"] = "mfa";
        using var undated = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=stale", undated.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Null(await _test.WithDbAsync(db => db.Sessions.Select(s => s.ConfirmedProvider).SingleAsync(Ct)));

        // Neither does one from the future. A clock that's a little ahead is fine.
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddSeconds(90).ToUnixTimeSeconds();
        using var ahead = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=clock", ahead.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Null(await _test.WithDbAsync(db => db.Sessions.Select(s => s.ConfirmedProvider).SingleAsync(Ct)));

        Assert.Contains("clock on both servers", OidcConfirm.Words("clock"), StringComparison.Ordinal);
        Assert.Equal(OidcTimeFault.ClockAhead, await TimeFaultAsync());

        // Somebody SHIP still remembers has a time that looks right, and a refused confirmation proves nothing either: the
        // clock is still wrong, so the note stays.
        _test.Idp.Clock = TimeSpan.FromSeconds(90);
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddMinutes(-20).ToUnixTimeSeconds();
        using var other = _test.Client();
        using (await _test.SignInAsync(other, OidcPresets.Ship))
        {
        }

        Assert.Equal(2, await _test.WithDbAsync(db => db.Sessions.CountAsync(Ct)));
        Assert.Equal(OidcTimeFault.ClockAhead, await TimeFaultAsync());
        using var stale = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=stale", stale.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(OidcTimeFault.ClockAhead, await TimeFaultAsync());
        _test.Idp.Claims.Remove("auth_time");
        using var none = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=stale", none.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(OidcTimeFault.ClockAhead, await TimeFaultAsync());
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddSeconds(90).ToUnixTimeSeconds();
        using var still = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=clock", still.Headers.Location!.OriginalString, StringComparison.Ordinal);

        // Behind: a new sign-in there looks old. An old one is still just old.
        _test.Idp.Clock = TimeSpan.FromMinutes(-5);
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddMinutes(-5).AddSeconds(-1).ToUnixTimeSeconds();
        using var behind = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=clock", behind.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(OidcTimeFault.ClockBehind, await TimeFaultAsync());
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddMinutes(-25).ToUnixTimeSeconds();
        using var old = await BackAsync(client, await StartConfirmAsync());
        Assert.Contains("confirm=stale", old.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(OidcTimeFault.ClockBehind, await TimeFaultAsync());
        // None of that confirmed anything. The other browser's sign-in had its second step, so it counts from then, as a sign-in.
        var sessions = await _test.WithDbAsync(db => db.Sessions.OrderBy(s => s.AuthTime != null).Select(s => s.ConfirmedProvider).ToListAsync(Ct));
        Assert.Null(sessions[0]);
        Assert.StartsWith("in:ship#", sessions[1], StringComparison.Ordinal);

        _test.Idp.Clock = default;

        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddSeconds(50).ToUnixTimeSeconds();
        using var done = await BackAsync(client, await StartConfirmAsync());
        Assert.Equal(1, await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.ConfirmedProvider!.StartsWith("mfa:ship#"), Ct)));
        Assert.Null(await TimeFaultAsync());
    }

    // What an Admin sees on SHIP's page under Single sign-on.
    private async Task<OidcTimeFault?> TimeFaultAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var provider = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(OidcPresets.Ship), Ct);
        return await OidcSignInTimes.FaultAsync(store, OidcPresets.Find(OidcPresets.Ship)!, provider, Ct);
    }

    [Fact]
    public async Task While_ships_directory_is_down_the_page_says_so_and_offers_the_local_account()
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        using var client = _test.Client();

        using var down = await ErrorAsync(client, await OidcTestApp.StartAsync(client, OidcPresets.Ship), "temporarily_unavailable");
        var page = WebUtility.HtmlDecode(await down.Content.ReadAsStringAsync(Ct));

        Assert.Contains("SHIP can't reach the directory right now. Try again in a moment.", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/signin/local\"", page, StringComparison.Ordinal);

        // The same when SHIP's token address is what fails, or SHIP no longer takes HomePort's secret.
        foreach (var (status, body) in new[] { (HttpStatusCode.ServiceUnavailable, "oops"), (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""") })
        {
            _test.Idp.TokenError = (status, body);
            using var later = await BackAsync(client, await OidcTestApp.StartAsync(client, OidcPresets.Ship));
            Assert.Contains("href=\"/signin/local\"", await later.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // Turned away by SHIP: not something the Local account is for.
        using var denied = await ErrorAsync(client, await OidcTestApp.StartAsync(client, OidcPresets.Ship), "access_denied");
        Assert.DoesNotContain("/signin/local", await denied.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private static async Task<HttpResponseMessage> ErrorAsync(HttpClient client, Uri authorize, string error) =>
        await client.GetAsync(new Uri($"/api/v2/oidc/ship/callback?error={error}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);

    [GeneratedRegex("""href="(?<url>/api/v2/oidc/ship/authorize[^"]*)">Sign in again""")]
    private static partial Regex SignInAgain();

    private static async Task<HttpResponseMessage> DeniedAsync(HttpClient client, Uri authorize, string? reason) =>
        await client.GetAsync(new Uri($"/api/v2/oidc/ship/callback?error=access_denied{(reason is null ? null : $"&error_description={Uri.EscapeDataString(reason)}")}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);

    [Fact]
    public async Task While_its_off_the_switch_still_decides_whether_the_provider_is_asked()
    {
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => (p.TrustProviderTwoFactor, p.TwoFactor, p.TwoFactorAcr) = (false, OidcProviderSettings.TwoFactorEveryone, MfaAcr));
        _test.Idp.Claims = FakeIdp.Person(Guid.NewGuid().ToString(), "sam", null);
        _test.Idp.Claims["amr"] = new[] { "pwd", "mfa" };
        using var client = _test.Client();

        using var refused = await _test.SignInAsync(client, OidcPresets.Ship);

        Assert.Contains("Sign in another way", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Somebody_with_a_homeport_code_is_asked_for_it_when_ship_proves_nothing()
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await SetSecretAsync(PasswordSignIn.TotpSecretName(user.Id), Totp.NewSecret());
        await StartAsync(p => (p.TrustProviderTwoFactor, p.TwoFactor, p.TwoFactorAcr) = (false, OidcProviderSettings.TwoFactorAdmins, MfaAcr));
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client, OidcPresets.Ship);

        Assert.StartsWith(AuthSetup.SignInPath, response.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("single sign-on")]
    public async Task Users_warns_when_sign_in_with_ship_is_switched_off(string off)
    {
        var id = Ship.Person("alex");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        using var client = await _test.SignedInClientAsync(root);
        const string warning = "Sign-in with SHIP is switched off";
        const string way = "hp-access-pill hp-access-method\"";
        var before = await client.GetStringAsync(new Uri("/admin/users", UriKind.Relative), Ct);
        Assert.DoesNotContain(warning, before, StringComparison.Ordinal);

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            if (off == "provider")
            {
                var section = OidcProviderSettings.SectionFor(OidcPresets.Ship);
                var provider = await store.GetAsync<OidcProviderSettings>(section, Ct);
                provider.Enabled = false;
                await store.SaveAsync(section, provider, Ct);
            }
            else
            {
                var settings = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
                settings.Enabled = false;
                await store.SaveAsync(OidcSettings.Section, settings, Ct);
            }
        }

        var after = await client.GetStringAsync(new Uri("/admin/users", UriKind.Relative), Ct);
        Assert.Contains(warning, after, StringComparison.Ordinal);
        Assert.Contains(way, before, StringComparison.Ordinal);
        Assert.DoesNotContain(way, after, StringComparison.Ordinal);

        // Nothing to say once HomePort doesn't follow SHIP.
        await SetAsync(on: false);
        Assert.DoesNotContain(warning, await client.GetStringAsync(new Uri("/admin/users", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_a_removed_ship_link_is_said_to_come_back()
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        await LinkAsync(user.Id, id);
        await LinkAsync(user.Id, Guid.NewGuid(), "google", "https://accounts.example.com");

        var google = await CommandAsync("unlink", "alex", "google");
        Assert.Contains("Removed alex's google link", google, StringComparison.Ordinal);
        Assert.DoesNotContain("links it again", google, StringComparison.Ordinal);
        Assert.Contains("links it again", await CommandAsync("unlink", "alex", OidcPresets.Ship), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_password_card_leads_to_the_password_page_only_while_its_on(bool on)
    {
        var id = Ship.Person("alex");
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.DirectoryObjectId, u.PasswordHash) = (id, UserRules.HashPassword(u, Password)));
        await StartAsync();
        using var client = await _test.SignedInClientAsync(alex);
        await SetAsync(on);

        var page = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);

        Assert.Equal(on, page.Contains("The password you sign in with is changed on its own page", StringComparison.Ordinal));
        Assert.Equal(!on, page.Contains("password-confirm", StringComparison.Ordinal));
        Assert.DoesNotContain("LDAP or Active Directory", page, StringComparison.Ordinal);
    }

    /// <summary>
    /// For somebody SHIP decides about, the check of the account stops a link as well. The Local account isn't one of them,
    /// so only the first check stops a link it still had from before.
    /// </summary>
    [Fact]
    public async Task No_reset_link_works_while_its_on_not_even_one_for_the_local_account()
    {
        var local = await _test.AddUserAsync("rescue", GroupLevels.Admin, "rescue@example.com", u => (u.IsLocalAccount, u.PasswordHash) = (true, UserRules.HashPassword(u, Password)));
        await UseRecoveryAsync();
        await SetAsync(on: true);
        var token = await _test.WithDbAsync(async db =>
        {
            var issued = AccountTokens.Issue(db,
                new AccountToken { Purpose = AccountToken.ResetPurpose, TokenHash = string.Empty, UserId = local.Id, Email = "rescue@example.com", SecurityStamp = local.SecurityStamp },
                _test.Time.GetUtcNow().UtcDateTime, AccountTokens.ResetLifetime);
            await db.SaveChangesAsync(Ct);
            return issued;
        });

        Assert.Equal(ResetResult.InvalidLink, await WithHttpAsync(http => PasswordRecovery.ResetAsync(http, token, Password + "2", Password + "2")));
        await SetAsync(on: false);
        Assert.Equal(ResetResult.Changed, await WithHttpAsync(http => PasswordRecovery.ResetAsync(http, token, Password + "2", Password + "2")));
    }

    [Fact]
    public async Task A_reset_asked_for_before_its_on_sends_nothing_afterwards()
    {
        await _test.AddUserAsync("alex", GroupLevels.User, "alex@example.com", u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await UseRecoveryAsync();

        await SetAsync(on: true);
        Assert.Equal(0, await AfterAsync());
        await SetAsync(on: false);
        Assert.NotEqual(0, await AfterAsync());

        // What a queued request did: it audits everything, also a mail that says to look elsewhere.
        async Task<int> AfterAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await PasswordRecovery.ProcessAsync(scope.ServiceProvider, "alex", "192.0.2.9", Ct);
            return await _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action.StartsWith(PasswordRecovery.RequestAction), Ct));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Directory_groups_move_and_refuse_nobody_while_its_on(bool on)
    {
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.AuthSource, u.PasswordHash) = (DirectoryIdentity.Provider, "kept"));
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = "ldap://ldap.example.com", Subject = "alex", UserId = user.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        await SetAsync(on);
        var link = new IdentityLink(DirectoryIdentity.Provider, "ldap://ldap.example.com", "alex");
        var decision = new DirectoryGroupDecision(DirectoryGroupOutcome.Mapped, GroupLevels.PowerUser, null, []);

        var refusal = await _test.WithDbAsync(db => DirectoryGroupSync.RefuseAsync(db, user.Id, link, user.SecurityStamp, "kept", DateTime.UtcNow, NullLogger.Instance, Ct));
        Assert.Equal(on ? DirectoryRefusal.Denied : DirectoryRefusal.Refused, refusal);
        Assert.Equal(on ? "kept" : null, (await UserAsync(user.Id)).PasswordHash);

        var change = await _test.WithDbAsync(db => DirectoryGroupSync.ApplyAsync(db, new DirectoryGroupSettings(), user.Id, link, null, decision, DateTime.UtcNow, NullLogger.Instance, Ct));
        Assert.Equal(on, change is null);
        Assert.Equal(on ? GroupLevels.User : GroupLevels.PowerUser, (await UserAsync(user.Id)).GroupId);
    }

    /// <summary>The checks inside the writes refuse the directory's answer too, but then the password saved here would count.</summary>
    [Fact]
    public async Task A_slow_directory_sign_in_never_falls_back_to_the_homeport_password()
    {
        using var directory = new SigninFixture();
        await directory.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldap.example.com"], BaseDn = "dc=example,dc=com" });
        directory.Ldap.Accounts["alex"] = Password;
        directory.Ldap.People["alex"] = new LdapPerson("alex@example.com", "Alex", null);
        await directory.AddUserAsync("alex", Password);
        directory.Ldap.DuringBind = () => directory.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeIdp.Issuer });

        Assert.NotEqual(SignInStatus.Success, await CheckAsync());
        directory.Ldap.DuringBind = null;
        await directory.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings());
        Assert.Equal(SignInStatus.Success, await CheckAsync());

        Task<SignInStatus> CheckAsync() => directory.WithScopeAsync(async services =>
        {
            var signIn = services.GetRequiredService<PasswordSignIn>();
            return (await signIn.CheckPasswordAsync(new DefaultHttpContext { RequestServices = services }, await signIn.GetSettingsAsync(Ct), "alex", Password, Ct)).Status;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_recheck_answered_by_another_issuer_ends_the_session_only_while_its_on(bool on)
    {
        // The provider points at the SHIP HomePort follows, but its tokens say they're from somewhere else.
        _test.Idp.TokenIssuer = OtherShip;
        await _test.AddUserAsync("alex", GroupLevels.User);
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => (p.TrustUsernames, p.RecheckHours) = (true, 4));
        _test.Idp.Claims = FakeIdp.Person(Guid.NewGuid().ToString(), "alex", null);
        using var client = _test.Client();
        using (await _test.SignInAsync(client, OidcPresets.Ship))
        {
        }

        Assert.False(await _test.WithDbAsync(db => db.Sessions.Select(s => s.Revoked).SingleAsync(Ct)));
        await SetAsync(on);
        _test.Time.Offset += TimeSpan.FromHours(5);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/account/security", UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.Add("Sec-Fetch-Mode", "navigate");
        request.Headers.Add("Sec-Fetch-Dest", "document");
        using var asked = await client.SendAsync(request, Ct);
        Assert.StartsWith(FakeIdp.Issuer + "/authorize", asked.Headers.Location!.OriginalString, StringComparison.Ordinal);

        using var back = await BackAsync(client, asked.Headers.Location);

        Assert.Equal(on, await _test.WithDbAsync(db => db.Sessions.Select(s => s.Revoked).SingleAsync(Ct)));
    }

    private async Task<HttpResponseMessage> BackAsync(HttpClient client, Uri authorize) =>
        await client.GetAsync(new Uri($"/api/v2/oidc/ship/callback?code={_test.Idp.Approve(authorize)}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);

    private async Task UseRecoveryAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings { RecoveryEnabled = true, RecoveryForAdmins = true }, Ct);
        await store.SaveAsync(MailSettings.Section, new MailSettings { Host = "smtp.example.com", FromAddress = "homeport@example.com", PortalUrl = "https://portal.example.com" }, Ct);
    }
}
