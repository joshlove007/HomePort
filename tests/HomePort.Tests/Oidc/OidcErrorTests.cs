using System.Net;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>What people read when a provider, or SHIP, answers a sign-in with an error.</summary>
public sealed class OidcErrorTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static readonly OidcSender Other = new("Example ID");
    private static readonly OidcSender Ship = new("SHIP", Ship: true);
    private static readonly OidcSender Entra = new("Microsoft Entra ID", Entra: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    /// <summary>RFC 6749 4.1.2.1 and 5.2, OpenID Connect Core 3.1.2.6, and Unmet Authentication Requirements.</summary>
    public static TheoryData<string> Codes =>
    [
        "invalid_request", "unauthorized_client", "access_denied", "unsupported_response_type", "invalid_scope", "server_error", "temporarily_unavailable",
        "invalid_client", "invalid_grant", "unsupported_grant_type",
        "interaction_required", "login_required", "account_selection_required", "consent_required", "invalid_request_uri", "invalid_request_object",
        "request_not_supported", "request_uri_not_supported", "registration_not_supported", "unmet_authentication_requirements",
    ];

    // What only the provider having trouble, or no verdict at all, is called.
    private const string TroubleWords = "can't reach the directory right now|is too busy or down|had a problem on its side";

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_standard_code_says_what_to_do(string code)
    {
        // One function for every place and every provider: the same code means the same in each.
        var answers = from place in Enum.GetValues<OidcErrorPlace>()
                      from sender in new[] { Other, Ship, Entra, OidcSender.Unknown }
                      select (place, sender, problem: OidcErrors.Answered(place, sender, code, "Call 555-0100"));
        var kind = code is "server_error" or "temporarily_unavailable" ? OidcErrorKind.Trouble
            : code is "access_denied" or "login_required" or "interaction_required" or "account_selection_required" or "consent_required" or
                "unmet_authentication_requirements" or "invalid_grant" ? OidcErrorKind.Refused : OidcErrorKind.SetUp;

        Assert.All(answers, answer =>
        {
            var problem = answer.problem;
            AssertKind(kind, problem);
            Assert.Equal($"{code}: Call 555-0100", problem.ProviderSaid);
            Assert.EndsWith($"(The provider sent: {code}: Call 555-0100)", problem.LogText, StringComparison.Ordinal);
            Assert.Equal(answer.sender.Ship && code == "temporarily_unavailable", problem.Message.Contains("can't reach the directory", StringComparison.Ordinal));
            Assert.DoesNotMatch("[a-z,] The identity provider", problem.Message + problem.ForAdmins);
            Assert.DoesNotContain("doesn't know", problem.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("555-0100", problem.Message + problem.ForAdmins, StringComparison.Ordinal);
            Assert.DoesNotContain(code, problem.Message + problem.ForAdmins, StringComparison.Ordinal);
            Assert.Matches("(?i)try again|ask an admin|start again|check them", problem.Message);
        });
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    // The status or the page around it says the provider is in trouble: what it says inside isn't its verdict.
    [InlineData(null, true)]
    [InlineData("invalid_grant", true)]
    [InlineData("invalid_client", true)]
    [InlineData("temporarily_unavailable", true)]
    [InlineData("made_up", true)]
    public void No_verdict_is_called_trouble_and_treated_as_trouble(string? code, bool trouble)
    {
        foreach (var place in Enum.GetValues<OidcErrorPlace>())
        {
            foreach (var sender in new[] { Other, Ship, Entra, OidcSender.Unknown })
            {
                AssertKind(OidcErrorKind.Trouble, OidcErrors.Answered(place, sender, code, "AADSTS7000222: x", [7000222], trouble: trouble));
            }
        }
    }

    [Fact]
    public void An_unknown_code_is_a_verdict()
    {
        foreach (var place in Enum.GetValues<OidcErrorPlace>())
        {
            AssertKind(OidcErrorKind.SetUp, OidcErrors.Answered(place, Ship, "made_up", null));
        }
    }

    // The words, the kind and what's thrown say the same.
    private static void AssertKind(OidcErrorKind kind, OidcSignInException problem)
    {
        Assert.Equal(kind, problem.Kind);
        Assert.Equal(kind == OidcErrorKind.Trouble, problem is OidcProviderUnreachableException);
        Assert.Equal(kind == OidcErrorKind.Trouble, System.Text.RegularExpressions.Regex.IsMatch(problem.Message, TroubleWords));
        Assert.Equal(kind != OidcErrorKind.Refused, problem.StopsEverybody);
    }

    [Theory]
    [InlineData("ship", "", "SHIP can't reach the directory right now. Try again in a moment.")]
    // SHIP set up by hand through another provider.
    [InlineData("keycloak", "SHIP", "SHIP can't reach the directory right now. Try again in a moment.")]
    [InlineData("keycloak", "Example ID", "Example ID is too busy or down for maintenance right now. Try again in a moment.")]
    public async Task A_provider_that_cant_answer_is_named(string provider, string name, string expected)
    {
        await _test.ConfigureAsync(provider, provider: p => p.Name = name);

        var page = await AnswerAsync(provider, "temporarily_unavailable", null);

        Assert.Contains(expected, page, StringComparison.Ordinal);
        Assert.Contains("For Admins: ", page, StringComparison.Ordinal);
        // HomePort doesn't follow SHIP here, so its own passwords work and there may be no Local account.
        Assert.DoesNotContain("/signin/local", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("login_required")]
    [InlineData("made_up")]
    [InlineData("<b>made up</b>")]
    public async Task Words_from_the_address_stay_off_the_page(string error)
    {
        await _test.ConfigureAsync("ship");

        var page = await AnswerAsync("ship", error, "Call 555-0100 for help");

        Assert.Contains("Sign-in didn't work", page, StringComparison.Ordinal);
        Assert.DoesNotContain("555-0100", page, StringComparison.Ordinal);
        Assert.DoesNotMatch("made.up", page);
    }

    [Fact]
    public void The_log_gets_one_short_line()
    {
        var line = OidcErrors.ForLog("server_error", "first\r\nsecond\u2028third\u202E" + new string('x', 1000));

        Assert.StartsWith("server_error: first second third", line, StringComparison.Ordinal);
        Assert.DoesNotContain('\u202E', line);
        Assert.InRange(line.Length, 200, 300);
    }

    [Fact]
    public async Task Without_following_ship_a_missing_second_step_has_the_way_there_too()
    {
        await _test.ConfigureAsync("ship", provider: p => (p.TrustProviderTwoFactor, p.TwoFactor, p.TwoFactorAcr) = (true, OidcProviderSettings.TwoFactorEveryone, "mfa"));
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var client = _test.Client();
        using var start = await client.GetAsync(new Uri("/api/v2/oidc/ship/authorize?rd=%2Faccount%3Fa%3D1%26b%3D2", UriKind.Relative), Ct);
        using var first = await client.GetAsync(
            new Uri($"/api/v2/oidc/ship/callback?code={_test.Idp.Approve(start.Headers.Location!)}&state={QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"]}", UriKind.Relative), Ct);

        using var denied = await client.GetAsync(Callback("ship", first.Headers.Location!, "access_denied", "Set one up."), Ct);

        var page = WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync(Ct));
        Assert.Contains($"href=\"{FakeIdp.Issuer}/me?dock_standalone=1#authenticator\" target=\"_blank\" rel=\"noopener\">Set it up in SHIP", page, StringComparison.Ordinal);
        // The page they were after comes along.
        Assert.Contains("href=\"/api/v2/oidc/ship/authorize?rd=%2Faccount%3Fa%3D1%26b%3D2\">Sign in again", page, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
    }

    [Theory]
    [InlineData("ship", "This app needs a second factor.", true)]
    [InlineData("ship", null, false)]
    [InlineData("keycloak", "The user said no.", false)]
    public async Task Ship_wanting_a_second_step_itself_has_the_way_there(string provider, string? reason, bool setUp)
    {
        await _test.ConfigureAsync(provider);

        var page = await AnswerAsync(provider, "access_denied", reason);

        Assert.Equal(setUp, page.Contains("Set it up in SHIP", StringComparison.Ordinal));
        Assert.Equal(!setUp, page.Contains("Sign-in was cancelled or denied.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(65001, "needs consent")]
    [InlineData(50105, "isn't assigned")]
    [InlineData(7000222, "client secret has expired")]
    [InlineData(700027, "HomePort's certificate")]
    public void Microsofts_codes_only_count_from_entra_and_never_from_a_link(int number, string words)
    {
        foreach (var place in Enum.GetValues<OidcErrorPlace>())
        {
            foreach (var sender in new[] { Other, Ship, Entra, OidcSender.Unknown })
            {
                var counts = sender == Entra && place != OidcErrorPlace.Link;
                Assert.Equal(counts, OidcErrors.Answered(place, sender, "invalid_request", $"AADSTS{number}: x").Message.Contains(words, StringComparison.Ordinal));
                Assert.Equal(counts, OidcErrors.Answered(place, sender, "invalid_request", null, [number]).Message.Contains(words, StringComparison.Ordinal));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void No_answer_is_either_down_or_set_up_wrong(bool ship)
    {
        var sender = ship ? Ship : Other;
        foreach (var cause in new Exception[] { new HttpRequestException("cause"), new System.Text.Json.JsonException("cause"), new TaskCanceledException("cause") })
        {
            var down = Assert.IsType<OidcProviderUnreachableException>(OidcErrors.NoAnswer(cause, sender));
            Assert.Equal($"{sender.Name} can't be reached right now. Try again in a moment. (cause)", down.LogText);
            Assert.True(down.StopsEverybody);
        }

        foreach (var cause in new Exception[] { OidcConfigurationException.Missing("jwks_uri"), new InvalidOperationException("cause"), new UriFormatException("cause") })
        {
            var wrong = Assert.IsType<OidcSignInException>(OidcErrors.NoAnswer(cause, sender));
            Assert.StartsWith(sender.Name + " isn't set up right", wrong.Message, StringComparison.Ordinal);
            Assert.Equal(cause is OidcConfigurationException ? "The provider's discovery document is missing jwks_uri." : "HomePort's log has the error.", wrong.ForAdmins);
            Assert.EndsWith($"({cause.Message})", wrong.LogText, StringComparison.Ordinal);
            Assert.True(wrong.StopsEverybody);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_field_at_the_provider_isnt_called_unreachable(bool linking)
    {
        _test.Idp.JwksUri = string.Empty;
        await _test.ConfigureAsync("ship");
        var person = await _test.AddUserAsync("ann", GroupLevels.User);
        using var client = linking ? await _test.SignedInClientAsync(person) : _test.Client();
        client.DefaultRequestHeaders.Add("Accept", "text/html");
        var session = await _test.WithDbAsync(db => db.Sessions.Select(s => s.Id).SingleOrDefaultAsync(Ct));
        var start = linking
            ? "/oidc/ship/link?ticket=" + OidcLinkTickets.Issue(_test.App.Services.GetRequiredService<IMemoryCache>(), session!, await _test.StampAsync(person.Id), "ship")
            : "/api/v2/oidc/ship/authorize";

        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri(start, UriKind.Relative), Ct));

        Assert.Contains("SHIP isn't set up right for HomePort", page, StringComparison.Ordinal);
        Assert.Contains("For Admins: The provider's discovery document is missing jwks_uri.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("can't be reached", page, StringComparison.Ordinal);

        // It isn't read again for every request. Fixed at the provider, it works once HomePort reads it again.
        _test.Idp.JwksUri = FakeIdp.Issuer + "/jwks";
        using var other = _test.Client();
        using var soon = await other.GetAsync(new Uri("/api/v2/oidc/ship/authorize", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, soon.StatusCode);
        var saved = await _test.App.Services.CreateScope().ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("ship"), Ct);
        _test.App.Services.GetRequiredService<IMemoryCache>().Remove(OidcHttp.DiscoveryKey(OidcPresets.Find("ship")!.DiscoveryUrlFor(saved)!));
        await OidcTestApp.StartAsync(other, "ship");
    }

    [Theory]
    // Another provider's token address never gets Microsoft's advice, and SHIP's gets SHIP's own.
    [InlineData("keycloak", """{"error":"invalid_grant","error_description":"AADSTS7000222: x","error_codes":[7000222]}""", "didn't accept this sign-in any more")]
    [InlineData("entra", """{"error":"invalid_client","error_description":"AADSTS7000222: x","error_codes":[7000222]}""", "client secret has expired")]
    [InlineData("ship", """{"error":"temporarily_unavailable"}""", "SHIP can't reach the directory right now.")]
    [InlineData("keycloak", """{"error":"temporarily_unavailable"}""", "is too busy or down for maintenance right now.")]
    public async Task The_token_address_says_whose_it_is(string provider, string answer, string expected)
    {
        await _test.ConfigureAsync(provider);
        _test.Idp.TokenError = (HttpStatusCode.BadRequest, answer);
        using var client = _test.Client();
        using var response = await _test.SignInAsync(client, provider);

        Assert.Contains(expected, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
    }

    [Theory]
    // Microsoft's codes in a link somebody made up, or from another provider.
    [InlineData("entra", false, false)]
    [InlineData("ship", true, false)]
    [InlineData("entra", true, true)]
    public async Task Microsofts_codes_only_count_from_entra_in_a_sign_in_started_here(string provider, bool started, bool counts)
    {
        await _test.ConfigureAsync(provider);
        const string description = "AADSTS7000222: expired";
        using var client = _test.Client();
        using var response = await client.GetAsync(
            started ? Callback(provider, await OidcTestApp.StartAsync(client, provider), "x", description) : new Uri($"/api/v2/oidc/{provider}/callback?error=x&error_description={Uri.EscapeDataString(description)}", UriKind.Relative), Ct);

        Assert.Equal(counts, (await response.Content.ReadAsStringAsync(Ct)).Contains("client secret has expired", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_provider_without_a_name_reads_as_a_sentence()
    {
        using var client = _test.Client();

        var page = await client.GetStringAsync(new Uri("/api/v2/oidc/nobody/callback?error=server_error", UriKind.Relative), Ct);

        Assert.Contains("look in the identity provider", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text/html,application/xhtml+xml", true)]
    [InlineData("application/json", false)]
    public async Task A_provider_that_cant_be_reached_shows_a_browser_a_page(string accept, bool page)
    {
        _test.Idp.DiscoveryDown = true;
        await _test.ConfigureAsync("ship");
        using var client = _test.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/oidc/ship/authorize?rd=%2Faccount", UriKind.Relative));
        request.Headers.Add("Accept", accept);

        using var response = await client.SendAsync(request, Ct);

        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(page ? HttpStatusCode.OK : HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(page, body.Contains("SHIP can't be reached right now. Try again in a moment.", StringComparison.Ordinal));
        Assert.Equal(page, body.Contains("href=\"/api/v2/oidc/ship/authorize?rd=%2Faccount\">Try again", StringComparison.Ordinal));
        Assert.Equal(!page, body.Contains("Failed to generate authorization URL", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "sign in again")]
    [InlineData(true, "try again")]
    public void Linking_an_account_isnt_called_signing_in(bool linking, string words)
    {
        Assert.Contains("come back here and " + words, OidcAssurance.NoSecondStepInShip("SHIP", canOpen: true, linking), StringComparison.Ordinal);
    }

    private async Task<string> AnswerAsync(string provider, string error, string? description)
    {
        using var client = _test.Client();
        using var response = await client.GetAsync(Callback(provider, await OidcTestApp.StartAsync(client, provider), error, description), Ct);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
    }

    private static Uri Callback(string provider, Uri authorize, string error, string? description) => new(QueryHelpers.AddQueryString($"/api/v2/oidc/{provider}/callback", new Dictionary<string, string?>
    {
        ["state"] = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString(),
        ["error"] = error,
        ["error_description"] = description,
    }), UriKind.Relative);
}
