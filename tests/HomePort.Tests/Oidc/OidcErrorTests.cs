using System.Net;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Oidc;

/// <summary>What people read when a provider, or SHIP, answers a sign-in with an error.</summary>
public sealed class OidcErrorTests : IDisposable
{
    private readonly OidcTestApp _test = new();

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

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_standard_code_says_what_to_do(string code)
    {
        const string raw = "Call 555-0100";
        OidcProblem[] problems =
        [
            OidcErrors.ForAuthorizeError(code, raw, "Example ID"), OidcErrors.ForAuthorizeError(code, raw, "SHIP", ship: true), OidcErrors.ForTokenError(code, raw, [], false, "Example ID"),
        ];

        Assert.All(problems, problem =>
        {
            Assert.DoesNotContain("doesn't know", problem.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("555-0100", problem.Message + problem.ForAdmins, StringComparison.Ordinal);
            Assert.DoesNotContain(code, problem.Message + problem.ForAdmins, StringComparison.Ordinal);
            Assert.Matches("(?i)try again|ask an admin|start again|check them", problem.Message);
        });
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
    [InlineData("server_error", true)]
    [InlineData("invalid_client", true)]
    [InlineData("invalid_grant", false)]
    [InlineData("unmet_authentication_requirements", false)]
    [InlineData("access_denied", false)]
    public void Only_what_stops_everybody_counts_as_that(string code, bool everybody)
    {
        Assert.Equal(everybody, OidcErrors.ForAuthorizeError(code, null, "SHIP", ship: true).StopsEverybody);
        Assert.Equal(everybody, OidcErrors.ForTokenError(code, null, [], false, "SHIP").StopsEverybody);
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
