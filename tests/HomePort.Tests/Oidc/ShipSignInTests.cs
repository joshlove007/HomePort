using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>SHIP as HomePort's sign-in provider: finding it, setting it up from its address, and the sign-in page.</summary>
public sealed class ShipSignInTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData("", "https://SHIP.example.com/.well-known/openid-configuration", true)]
    [InlineData("SHIP sign-in", "https://idp.example.com/.well-known/openid-configuration", true)]
    [InlineData("Shipyard", "https://idp.example.com/.well-known/openid-configuration", false)]
    // Another app on SHIP's host: another port, or a discovery document somewhere else.
    [InlineData("", "https://ship.example.com:5001/.well-known/openid-configuration", false)]
    [InlineData("", "https://ship.example.com/webman/sso/.well-known/openid-configuration", false)]
    public void A_provider_points_at_ship_by_name_or_by_where_it_is(string name, string discovery, bool ship) =>
        Assert.Equal(ship, ShipSignIn.PointsAtShip(name, discovery, ["https://ship.example.com/"]));

    [Theory]
    [InlineData("https://ship.example.com/.well-known/openid-configuration", true)]
    [InlineData("https://ship.example.com/realms/other/.well-known/openid-configuration", false)]
    [InlineData("https://ship.example.com:5001/.well-known/openid-configuration", false)]
    [InlineData("https://idp.example.com/.well-known/openid-configuration", false)]
    public void A_provider_connect_ship_set_up_counts_while_it_points_at_that_ship(string discovery, bool ship) =>
        Assert.Equal(ship, ShipSignIn.PointsAtShip(new OidcProviderSettings { ConnectedShip = "https://ship.example.com" }, discovery, []));

    [Theory]
    [InlineData("ship.example.com", "https://ship.example.com")]
    [InlineData(" https://SHIP.example.com:443/.well-known/openid-configuration ", "https://ship.example.com")]
    [InlineData("https://user@ship.example.com", null)]
    [InlineData("ftp://ship.example.com", null)]
    public void An_address_becomes_ships_issuer(string typed, string? origin) => Assert.Equal(origin, ShipSignIn.Origin(typed));

    [Fact]
    public async Task Setting_it_up_makes_ship_the_main_button_and_signs_people_in()
    {
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var alice = await _test.AddUserAsync("alice", GroupLevels.User);

        Assert.Null(await SaveAsync(admin, Request(groups: true)));

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var config = await OidcConfig.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct);
            var ship = config.GetProvider(OidcPresets.Ship);
            Assert.True(config.Global.Enabled);
            Assert.Equal(FakeIdp.DiscoveryUrl, ship.DiscoveryUrl);
            Assert.Equal(["openid", "profile", "email", "groups"], ship.Scopes);
            Assert.Equal(("mfa", OidcProviderSettings.TwoFactorAdmins, true), (ship.TwoFactorAcr, ship.TwoFactor, ship.TrustUsernames));
            Assert.Equal(FakeIdp.ClientSecret, await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), Ct));
        }

        // A second save with the secret left masked keeps it.
        Assert.Null(await SaveAsync(admin, Request(secret: SecretStore.Masked)));

        using var client = _test.Client();
        var page = await PageAsync(client);
        Assert.Contains("class=\"hp-button hp-signin-sso-button\" href=\"/api/v2/oidc/ship/authorize", page, StringComparison.Ordinal);
        Assert.Contains("Sign in with SHIP", page, StringComparison.Ordinal);
        // The password form stays, behind its link.
        Assert.Contains("<details id=\"local\"", page, StringComparison.Ordinal);
        Assert.Contains("name=\"Password\"", page, StringComparison.Ordinal);

        using var response = await _test.SignInAsync(client, OidcPresets.Ship);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(alice.Id, await _test.WithDbAsync(db => db.ExternalLogins.Where(l => l.Provider == OidcPresets.Ship).Select(l => l.UserId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Setup_at_another_address_does_not_take_a_secret_file_along()
    {
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var section = OidcProviderSettings.SectionFor(OidcPresets.Ship);
        await _test.WithDbAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(section, new OidcProviderSettings
            {
                DiscoveryUrl = "https://old.ship.test/.well-known/openid-configuration",
                ClientSecretFile = "file:" + Path.Combine(_test.SecretFilesPath, "ship"),
            }, Ct);
            return true;
        });

        Assert.Equal(ShipSignIn.SecretFileMoved, await SaveAsync(admin, Request(secret: null)));
        Assert.Null(await SaveAsync(admin, Request()));
        Assert.Equal(string.Empty, (await _test.WithDbAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<OidcProviderSettings>(section, Ct))).ClientSecretFile);
    }

    [Fact]
    public async Task Setup_with_another_client_switches_off_what_was_trusted_and_says_so()
    {
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin, change: u => u.PasswordHash = "x"));
        IReadOnlyList<string>? heard = null;
        Assert.Null(await ShipSignIn.SaveAsync(_test.Scopes, admin, Request(), Ct, Confirmed.Passed, off => heard = off));
        Assert.Empty(heard!);

        // The page says it before: what this very save then does.
        var other = Request() with { ClientId = "other" };
        var stored = await StoredAsync();
        Assert.Equal(["trusting its two-factor", "linking people by their user name"], ShipSignIn.WouldForget(stored, other));
        Assert.Equal(["trusting its two-factor"], ShipSignIn.WouldForget(stored, other with { LinkByUsername = false }));
        Assert.Empty(ShipSignIn.WouldForget(stored, Request()));
        Assert.Empty(ShipSignIn.WouldForget(stored, Request(address: FakeIdp.Issuer.ToUpperInvariant())));
        Assert.Empty(ShipSignIn.WouldForget(new(), other));
        Assert.Null(await ShipSignIn.SaveAsync(_test.Scopes, admin, other, Ct, Confirmed.Passed, off => heard = off));

        Assert.Equal(["trusting its two-factor", "linking people by their user name"], heard!);
        var ship = await StoredAsync();
        Assert.Equal((false, false, "mfa"), (ship.TrustProviderTwoFactor, ship.TrustUsernames, ship.TwoFactorAcr));
    }

    [Fact]
    public async Task Setup_is_refused_for_co_admins_a_wrong_address_or_no_secret()
    {
        var coAdmin = await CallerAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin));
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));

        Assert.Equal(OidcAdminActions.AdminOnly, await SaveAsync(coAdmin, Request()));
        Assert.Contains("secret", await SaveAsync(admin, Request(secret: "")), StringComparison.Ordinal);
        // SHIP's issuer is what apps compare tokens with, so its address must be exactly that.
        Assert.Contains("SHIP says its address is " + FakeIdp.Issuer, await SaveAsync(admin, Request(address: "https://ship.test")), StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Settings.AnyAsync(s => s.Name == OidcProviderSettings.SectionFor(OidcPresets.Ship), Ct)));
    }

    [Fact]
    public async Task A_provider_pointed_at_ship_by_hand_is_the_ship_button_and_isnt_set_up_twice()
    {
        await _test.ConfigureAsync("keycloak", provider: p => p.DiscoveryUrl = "https://other.test/.well-known/openid-configuration");
        await _test.ConfigureAsync("generic");
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(ShipSettings.Section, new ShipSettings { Url = FakeIdp.Issuer }, Ct);
        }

        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        Assert.Contains("already set up through Single sign-on", await SaveAsync(admin, Request()), StringComparison.Ordinal);

        using var client = _test.Client();
        var page = await PageAsync(client);
        var buttons = Regex.Matches(page, "href=\"/api/v2/oidc/([a-z]+)/authorize").Select(m => m.Groups[1].Value);
        Assert.Equal(["generic", "keycloak"], buttons);
        Assert.Contains("Sign in with SHIP", page, StringComparison.Ordinal);
        Assert.Contains("src=\"icons/ship.svg\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_pages_walk_through_setup_then_offer_to_link_your_own_account()
    {
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(root);

        Assert.Contains("href=\"/admin/oidc/ship/setup\"", await GetAsync(client, "/admin/oidc"), StringComparison.Ordinal);
        var setup = await GetAsync(client, "/admin/oidc/ship/setup");
        Assert.Contains("http://localhost/api/v2/oidc/ship/callback", setup, StringComparison.Ordinal);
        Assert.Contains("Turn on SHIP sign-in", setup, StringComparison.Ordinal);

        Assert.Null(await SaveAsync(await CallerAsync(root), Request()));

        var overview = await GetAsync(client, "/admin/oidc");
        Assert.Contains("Link my account to SHIP", overview, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/oidc/ship\"", overview, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin/oidc/ship/setup\"", overview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_recheck_tells_the_provider_who_with_the_id_token()
    {
        await _test.ConfigureAsync("keycloak", provider: p => p.RecheckHours = 1);
        using var client = _test.Client();
        using (var signedIn = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        }

        _test.Time.Offset = TimeSpan.FromHours(2);
        using var page = await NavigateAsync(client);

        var query = QueryHelpers.ParseQuery(page.Headers.Location!.Query);
        Assert.Equal("none", query["prompt"].ToString());
        Assert.Equal(3, query["id_token_hint"].ToString().Split('.').Length);
    }

    [Fact]
    public async Task A_ship_recheck_without_an_id_token_signs_in_again_instead()
    {
        // An Admin turned signing out at SHIP too off, so nothing needed the ID token yet.
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => p.SignOutChosen = true);
        using var client = _test.Client();
        using (var signedIn = await _test.SignInAsync(client, OidcPresets.Ship))
        {
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        }

        // Re-checks turned on afterwards: the session kept no ID token.
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => p.RecheckHours = 1);
        _test.Time.Offset = TimeSpan.FromHours(2);
        using var page = await NavigateAsync(client);

        Assert.StartsWith("/signin?ended=recheck", page.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AllAsync(s => s.Revoked, Ct)));
    }

    private static async Task<HttpResponseMessage> NavigateAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/account/security", UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/html");
        return await client.SendAsync(request, Ct);
    }

    private Task<OidcProviderSettings> StoredAsync() =>
        _test.WithDbAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(OidcPresets.Ship), Ct));

    private static ShipSetupRequest Request(string address = FakeIdp.Issuer, string? secret = FakeIdp.ClientSecret, bool groups = false) =>
        new(address, FakeIdp.ClientId, secret, groups, LinkByUsername: true, AdminsNeedSecondStep: true);

    private Task<string?> SaveAsync(CurrentUser caller, ShipSetupRequest request) => ShipSignIn.SaveAsync(_test.Scopes, caller, request, Ct);

    private static async Task<string> GetAsync(HttpClient client, string path) =>
        WebUtility.HtmlDecode(await client.GetStringAsync(new Uri(path, UriKind.Relative), Ct));

    private static Task<string> PageAsync(HttpClient client) => GetAsync(client, "/signin");

    // These tests are about setting SHIP up, not confirming it (StepUpGapsTests).
    private async Task<CurrentUser> CallerAsync(User user)
    {
        await _test.NoSecondFactorAsync();
        var sessionId = Guid.NewGuid().ToString("N");
        await _test.WithDbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }
}
