using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Backups;
using HomePort.Web.SelfService;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Whatever is stored in a settings section, people with a password can sign in and open Account &gt; Security.</summary>
public sealed class DamagedSettingsTests : IDisposable
{
    private readonly SigninFixture _fixture = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("every text and list null")]
    [InlineData("every value an object")]
    public async Task Signing_in_with_a_password_works_whatever_is_damaged(string damage)
    {
        var admin = await _fixture.AddUserAsync("alex", "Correct-horse-1", GroupLevels.Admin);
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "generic", Issuer = "https://id.example.com", Subject = "sub-alex", UserId = admin.Id, Linked = DateTime.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync(Ct);
        });
        var failed = new List<string>();
        foreach (var (name, type) in Sections())
        {
            await _fixture.SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true });
            await _fixture.SaveAsync(OidcProviderSettings.SectionFor("generic"), new OidcProviderSettings { Enabled = true, ClientId = "homeport", DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration" });
            await StoreAsync(name, damage.StartsWith("every", StringComparison.Ordinal) ? Every(type, damage.EndsWith("null", StringComparison.Ordinal)) : damage);
            if (await ProblemAsync() is { } problem)
            {
                failed.Add($"{name}: {problem}");
            }

            await _fixture.Factory.UpdateAsync(async db => await db.Settings.ExecuteDeleteAsync(Ct));
        }

        Assert.True(failed.Count == 0, string.Join("\n", failed));
    }

    private static IEnumerable<(string Name, Type Type)> Sections() =>
        SettingsCheck.KnownSections.Where(s => !s.Key.StartsWith("homepage", StringComparison.Ordinal)).Select(s => (s.Key, s.First()))
            .Concat(OidcPresets.All.Select(p => (OidcProviderSettings.SectionFor(p.Id), typeof(OidcProviderSettings))))
            .Append(("known-issuer.generic", typeof(KnownIssuers.Known)));

    [Fact]
    public async Task The_Local_account_signs_in_whatever_is_damaged()
    {
        var secret = Totp.NewSecret();
        var local = await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        await _fixture.AddUserAsync("alex", "Correct-horse-1", GroupLevels.Admin);
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(local.Id), secret, Ct);
            return true;
        });
        var failed = new List<string>();
        foreach (var (name, _) in Sections())
        {
            await StoreAsync(name, "{");
            await _fixture.Factory.UpdateAsync(async db => await db.Users.ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpLastStep, (long?)null), Ct));
            using var client = _fixture.Factory.AnonymousClient();
            var (url, ip) = (new Uri("/signin/local", UriKind.Relative), SigninFixture.NewIp());
            using var page = await client.GetAsync(url, Ct);
            using var response = await SigninFixture.PostFormAsync(client, ip, url, await page.Content.ReadAsStringAsync(Ct), "signin-local",
                ("Username", "emergency"), ("Password", "Correct-horse-1"), ("Code", Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow))));
            if (SigninFixture.FindCookie(response, AuthSetup.CookieName) is null)
            {
                failed.Add($"{name}: {(int)page.StatusCode}, then {(int)response.StatusCode}");
            }

            // HomePort may be following SHIP, so nobody else gets in with a password then.
            if (name == ShipDirectorySettings.Section)
            {
                Assert.StartsWith("signing in", await ProblemAsync(), StringComparison.Ordinal);
            }

            await _fixture.Factory.UpdateAsync(async db => await db.Settings.ExecuteDeleteAsync(Ct));
        }

        Assert.True(failed.Count == 0, string.Join("\n", failed));
    }

    /// <summary>Nobody knows then whether only the directory may check passwords, so there's one way in.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"enabled":true,"mode":""}""")]
    [InlineData("""{"enabled":true,"mode":"both","groups":null}""")]
    [InlineData("""{"enabled":true,"mode":"both","hosts":[null]}""")]
    [InlineData("""{"mode":null}""")]
    [InlineData("""{"enabled":true,"mode":"externl"}""")]
    public async Task While_the_directorys_settings_cant_be_read_one_way_in_stays(string damage)
    {
        await _fixture.AddUserAsync("alex", "Correct-horse-1", GroupLevels.Admin);
        await _fixture.AddUserAsync("unlinked", "Correct-horse-1", GroupLevels.Admin, change: u => (u.AuthSource, u.DirectorySignInDisabled) = (DirectoryIdentity.Provider, true));
        await _fixture.AddUserAsync("from-directory", "Correct-horse-1", GroupLevels.Admin, change: u => u.AuthSource = DirectoryIdentity.Provider);
        await _fixture.AddUserAsync("copy", "Correct-horse-1", GroupLevels.Admin, change: u => u.PasswordFromDirectory = true);
        await _fixture.AddUserAsync("coadmin", "Correct-horse-1", GroupLevels.CoAdmin);
        await _fixture.AddUserAsync("own", "Correct-horse-1", GroupLevels.User, change: u => (u.PasswordFromDirectory, u.DirectorySignInDisabled) = (false, true));
        await StoreAsync(LdapSettings.Section, damage);

        string[] others = ["from-directory", "copy", "coadmin", "own", "nobody"];
        Assert.Null(await ProblemAsync());
        Assert.Null(await ProblemAsync("unlinked"));
        await AllRefusedAsync(others);

        // The Local account is the way in once there's one.
        await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        await AllRefusedAsync([.. others, "alex", "unlinked", "emergency"]);

        async Task AllRefusedAsync(string[] names)
        {
            foreach (var name in names)
            {
                using var client = _fixture.Factory.AnonymousClient();
                using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", name), ("Password", "Correct-horse-1"));
                Assert.True(SigninFixture.FindCookie(response, AuthSetup.CookieName) is null, name);
                // The same words for each, so they don't say who there is.
                Assert.Contains("An admin has to repair them first.", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>What can't be read isn't taken for the defaults where those allow more, and isn't saved over a bit at a time.</summary>
    [Fact]
    public async Task What_stands_in_allows_less_and_is_never_saved()
    {
        foreach (var section in new[] { SelfServiceSettings.Section, SigninSettings.Section, StepUpSettings.Section, LdapSettings.Section, PortalSettings.Section })
        {
            await StoreAsync(section, "{");
        }

        await _fixture.WithScopeAsync(async services =>
        {
            var store = services.GetRequiredService<SettingsStore>();
            var selfService = await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, Ct);
            Assert.True(selfService is { Damaged: true, RecoveryEnabled: false, RecoveryForAdmins: false, RegistrationOn: false });
            var signin = await store.GetAsync<SigninSettings>(SigninSettings.Section, Ct);
            Assert.True(signin is { MatchUserAgent: true, MatchUserIp: true, OrganizrCookieForwardAuthOnly: true, OrganizrCookieHostOnly: true, RetireLegacySessionCookie: true });
            var stepUp = await store.GetAsync<StepUpSettings>(StepUpSettings.Section, Ct);
            Assert.True(stepUp is { Ask: true, Required: true, Hours: 1 });
            Assert.All(Enum.GetValues<ConfirmGroup>(), group => Assert.Equal(ConfirmChoice.EveryTime, stepUp.ChoiceFor(group)));
            var portal = await store.GetAsync<PortalSettings>(PortalSettings.Section, Ct);
            var compatible = FramePolicy.For(new Tab { Name = "app", IframeSecurity = IframeSecurity.Compatible }, portal);
            Assert.Equal((FramePolicy.Strict, true), (compatible, portal.LimitsFrameSources));
            Assert.Contains("clipboard-write 'none'", compatible.AllowAttribute, StringComparison.Ordinal);
            Assert.Equal(FramePolicy.Recommended, FramePolicy.For(new Tab { Name = "app" }, portal));
            Assert.Equal(LdapSettings.External, (await store.GetAsync<LdapSettings>(LdapSettings.Section, Ct)).Mode);

            await Assert.ThrowsAsync<DamagedSettingsException>(() => store.SaveAsync(SigninSettings.Section, signin, Ct));
            Assert.Equal("{", await services.GetRequiredService<HomePortDb>().Settings.Where(s => s.Name == SigninSettings.Section).Select(s => s.Json).SingleAsync(Ct));

            // A page's whole form puts it right.
            await store.SaveWholeAsync(SigninSettings.Section, signin, Ct);
            Assert.False((await store.GetAsync<SigninSettings>(SigninSettings.Section, Ct)).Damaged);
            return true;
        });
    }

    private async Task<string?> ProblemAsync(string username = "alex")
    {
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        using var page = await client.GetAsync(new Uri("/signin", UriKind.Relative), Ct);
        if (page.StatusCode != HttpStatusCode.OK)
        {
            return $"the sign-in page says {(int)page.StatusCode}";
        }

        using var response = await SigninFixture.PostSignInPageAsync(client, ip, string.Empty, "signin", ("Username", username), ("Password", "Correct-horse-1"));
        if (SigninFixture.FindCookie(response, AuthSetup.CookieName) is not { } cookie)
        {
            return $"signing in says {(int)response.StatusCode}";
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/account/security", UriKind.Relative));
        request.Headers.Add("Cookie", $"{cookie.Name}={cookie.Value}");
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var account = await client.SendAsync(request, Ct);
        return account.StatusCode == HttpStatusCode.OK ? null : $"Account > Security says {(int)account.StatusCode}";
    }

    /// <summary>Read in one query, each section still gets its own check: a damaged one doesn't take the others with it.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"enabled":true,"clientId":null}""")]
    public async Task Sections_read_together_are_checked_one_by_one(string damage)
    {
        await _fixture.SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true });
        await _fixture.SaveAsync(OidcProviderSettings.SectionFor("generic"), new OidcProviderSettings { Enabled = true, ClientId = "homeport" });
        await StoreAsync(OidcProviderSettings.SectionFor("keycloak"), damage);
        await _fixture.WithScopeAsync(async services =>
        {
            var store = services.GetRequiredService<SettingsStore>();
            var config = await OidcConfig.LoadAsync(store, Ct);
            Assert.True(config.Global.Enabled);
            Assert.Equal(("homeport", false), (config.GetProvider("generic").ClientId, config.GetProvider("generic").Damaged));
            foreach (var preset in OidcPresets.All)
            {
                var alone = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(preset.Id), Ct);
                Assert.Equal(JsonSerializer.Serialize(alone), JsonSerializer.Serialize(config.GetProvider(preset.Id)));
                Assert.Equal(alone.Lost, config.GetProvider(preset.Id).Lost);
                Assert.Equal((preset.Id == "keycloak", preset.Id == "keycloak"), (alone.Damaged, config.GetProvider(preset.Id).Damaged));
            }

            var read = await store.ReadTogetherAsync([OidcSettings.Section], Ct);
            Assert.Throws<ArgumentException>(() => read.Get<OidcProviderSettings>(OidcProviderSettings.SectionFor("generic")));
            return true;
        });
    }

    /// <summary>Whichever way sign-in's settings are read, what waits for an Admin comes out the same, also from what stands in for damaged ones.</summary>
    [Theory]
    [InlineData("""{"enabled":true}""", false, "")]
    [InlineData("""{"enabled":true,"heldGroups":[]}""", false, "")]
    [InlineData("""{"enabled":true,"heldGroups":["Crew"],"heldFor":"https://ship.example.test","connectedShip":"https://ship.example.test"}""", false, "Crew")]
    [InlineData("""{"enabled":true,"heldGroups":["Crew"],"heldFor":null}""", false, "Crew")]
    [InlineData("""{"enabled":true,"heldGroups":null}""", true, "")]
    [InlineData("""{"enabled":true,"heldGroups":[null]}""", true, "")]
    [InlineData("""{"enabled":true,"heldGroups":"Crew"}""", true, "")]
    [InlineData("""{"enabled":true,"heldGroups":["Crew"],"scopes":5,"heldFor":"https://ship.example.test","connectedShip":"https://ship.example.test"}""", true, "Crew")]
    [InlineData("""{"enabled":true,"heldGroups":["Crew"],"heldFor":5}""", true, "Crew")]
    [InlineData("""{"enabled":true,"heldGroups":["Crew"],"connectedShip":5}""", true, "Crew")]
    [InlineData("""{"enabled":true,"heldGroups":["Crew"],"clientId":null}""", true, "Crew")]
    [InlineData("{", true, "")]
    [InlineData("null", true, "")]
    [InlineData("{}", true, "")]
    public async Task What_waits_is_the_same_read_alone_or_together(string json, bool damaged, string held)
    {
        foreach (var shared in new[] { """{"enabled":true,"groupMappings":{"Crew":0}}""", """{"enabled":true,"groupMappings":5}""", "{" })
        {
            await StoreAsync(OidcSettings.Section, shared);
            await StoreAsync(OidcProviderSettings.SectionFor("ship"), json);
            await _fixture.WithScopeAsync(async services =>
            {
                var store = services.GetRequiredService<SettingsStore>();
                var together = await OidcConfig.LoadAsync(store, Ct);
                var (global, alone) = (await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct), await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("ship"), Ct));
                Assert.Equal((Text(global), global.Damaged, Names(global.Lost)), (Text(together.Global), together.Global.Damaged, Names(together.Global.Lost)));
                var ship = together.GetProvider("ship");
                Assert.Equal((Text(alone), alone.Damaged, Names(alone.Lost)), (Text(ship), ship.Damaged, Names(ship.Lost)));
                Assert.Equal((damaged, held), (ship.Damaged, string.Join(',', ship.HeldGroups)));
                return true;
            });
        }

        static string Text<T>(T settings) => JsonSerializer.Serialize(settings);
        static string? Names(IReadOnlyCollection<string>? lost) => lost is null ? null : string.Join(',', lost.Order(StringComparer.Ordinal));
    }

    private async Task StoreAsync(string section, string json) => await _fixture.Factory.UpdateAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
        db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync(Ct);
    });

    private static string Every(Type type, bool nulls)
    {
        var json = JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, JsonSerializerOptions.Web) as JsonObject ?? [];
        foreach (var name in json.Select(p => p.Key).ToList())
        {
            if (!nulls)
            {
                json[name] = new JsonObject();
            }
            else if (json[name] is JsonObject or JsonArray || json[name]?.GetValueKind() == JsonValueKind.String)
            {
                json[name] = null;
            }
        }

        // On, so that what's damaged is used.
        if (nulls && json.ContainsKey("enabled"))
        {
            json["enabled"] = true;
        }

        return json.ToJsonString();
    }
}
