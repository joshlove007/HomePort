using System.Diagnostics;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>
/// An Admin whose only second step is single sign-on, with a password too, while that second step can't be used: it's still one,
/// so the password alone doesn't confirm anything.
/// </summary>
public sealed class SecondStepNotNowTests : IDisposable
{
    private const string TenantId = "0a1b2c3d-0000-4000-8000-00000000abcd";

    private const string TenantIssuer = $"https://login.microsoftonline.com/{TenantId}/v2.0";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData("name", GroupLevels.Admin)]
    [InlineData("name", GroupLevels.CoAdmin)]
    [InlineData("address", GroupLevels.Admin)]
    [InlineData("client", GroupLevels.Admin)]
    [InlineData("tenant", GroupLevels.Admin)]
    [InlineData("trust", GroupLevels.Admin)]
    [InlineData("off", GroupLevels.Admin)]
    [InlineData("off", GroupLevels.CoAdmin)]
    [InlineData("all off", GroupLevels.Admin)]
    public async Task A_second_step_that_cant_be_used_right_now_still_counts(string changed, int level)
    {
        var user = await AdminAsync("keycloak", FakeIdp.Issuer, level);
        await SaveAsync("keycloak");
        var session = await SessionAsync(user);
        Assert.Equal(["keycloak"], (await OffersAsync(user, session))[0].Providers.Select(p => p.Id));

        await SaveAsync("keycloak", p =>
        {
            (p.Enabled, p.TrustProviderTwoFactor) = (changed != "off", changed != "trust");
            (p.Name, p.ClientId) = (changed == "name" ? "Our sign-in" : p.Name, changed == "client" ? "other" : p.ClientId);
            (p.DiscoveryUrl, p.TenantId) = (changed == "address" ? "https://other.example.com/.well-known/openid-configuration" : p.DiscoveryUrl, changed == "tenant" ? "other" : p.TenantId);
        }, DateTime.UtcNow.AddMinutes(1), allOn: changed != "all off");

        foreach (var offer in await OffersAsync(user, session))
        {
            Assert.True(offer is { Password: false, Confirmed: false, Providers.Count: 0 }, $"{offer}");
            Assert.Contains("changed or switched off after you signed in", offer.Missing, StringComparison.Ordinal);
        }

        // Signing in again is the way on: the new session can confirm there, or goes by what they still have.
        await SaveAgeAsync(DateTime.UtcNow.AddHours(-1));
        var again = (await OffersAsync(user, await SessionAsync(user)))[0];
        var gone = changed is "off" or "all off";
        Assert.Equal(gone ? [] : ["keycloak"], again.Providers.Select(p => p.Id));
        Assert.Equal(gone || changed == "trust", again.Password);
    }

    [Theory]
    [InlineData("contoso.example")]
    [InlineData(TenantId)]
    public async Task A_provider_that_was_recognised_stays_so_while_it_cant_be_reached(string tenant)
    {
        var user = await EntraAdminAsync(tenant);
        Assert.Equal(SecondStep.Has, await StateAsync(user));
        // Nothing that counts has changed, and nothing is cached.
        await SaveAsync("entra", p => (p.TenantId, p.Name) = (tenant, "Work account"), DateTime.UtcNow.AddHours(-1));

        foreach (var hangs in new[] { false, true })
        {
            (_test.Idp.DiscoveryDown, _test.Idp.DiscoveryHangs) = (!hangs, hangs);
            Forget();
            Assert.Equal(SecondStep.Has, await StateAsync(user, inTransaction: hangs));
            Assert.Null(await OwnerAsync(user));
            foreach (var offer in await OffersAsync(user, await SessionAsync(user)))
            {
                Assert.True(offer is { Password: false, Providers.Count: 1 }, $"{offer}");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Not_knowing_whose_a_link_is_isnt_having_no_second_step(bool otherProvider)
    {
        var user = await EntraAdminAsync("contoso.example");
        if (otherProvider)
        {
            Assert.Equal(SecondStep.Has, await StateAsync(user));
            await SaveAsync("entra", p => p.TenantId = "other.example", DateTime.UtcNow.AddHours(-1));
        }

        _test.Idp.DiscoveryDown = true;
        Forget();

        Assert.Equal(SecondStep.NotNow, await StateAsync(user));
        Assert.Equal(SecondStep.NotNow, await StateAsync(user, inTransaction: true));
        var later = await OwnerAsync(user);
        Assert.Equal((503, "auth.owner-second-step-unknown"), (later?.Status, later?.Code));
        var session = await SessionAsync(user);
        foreach (var offer in await OffersAsync(user, session))
        {
            Assert.True(offer is { Password: false, Confirmed: false, Providers.Count: 0, SignInAgain: true }, $"{offer}");
            Assert.Contains("can't reach", offer.Missing, StringComparison.Ordinal);
        }

        // HomePort's own code works without the provider.
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP", Ct);
        }

        Assert.All(await OffersAsync(user, session), offer => Assert.True(offer.Code));
        Assert.Null(await OwnerAsync(user));
    }

    private const string Whole = """{"issuer":"ISSUER","authorization_endpoint":"https://idp.test/a","token_endpoint":"https://idp.test/t","jwks_uri":"https://idp.test/k"}""";

    /// <summary>Only a whole document for this address says whose the provider is. Anything else says nothing.</summary>
    [Theory]
    [InlineData("error", 503, "{}")]
    [InlineData("redirect not followed", 302, "")]
    [InlineData("empty", 200, "")]
    [InlineData("html", 200, "<html>Sign in to the network</html>")]
    [InlineData("null", 200, "null")]
    [InlineData("list", 200, "[]")]
    [InlineData("cut off", 200, """{"issuer":"https://login.micro""")]
    [InlineData("no issuer", 200, """{"error":"bad gateway"}""")]
    [InlineData("only an issuer", 200, """{"issuer":"https://login.microsoftonline.com/0a1b2c3d-0000-4000-8000-00000000ffff/v2.0"}""")]
    [InlineData("empty issuer", 200, Whole, "")]
    [InlineData("blank issuer", 200, Whole, "  ")]
    [InlineData("malformed issuer", 200, Whole, "not an address")]
    [InlineData("issuer template", 200, Whole, "https://login.microsoftonline.com/{tenantid}/v2.0")]
    [InlineData("issuer that's a number", 200, """{"issuer":42}""")]
    [InlineData("plain http", 200, Whole, "http://login.microsoftonline.com/0a1b2c3d-0000-4000-8000-00000000ffff/v2.0")]
    [InlineData("somewhere else's", 200, Whole, "https://portal.example.net")]
    [InlineData("somewhere else's, like a tenant", 200, Whole, "https://portal.example.net/0a1b2c3d-0000-4000-8000-00000000ffff/v2.0")]
    [InlineData("odd characters", 200, Whole, TenantIssuer, "made-up")]
    public async Task An_answer_that_isnt_the_providers_document_says_nothing(string what, int status, string body, string issuer = "", string charset = "utf-8")
    {
        var user = await EntraAdminAsync("contoso.example");
        var session = await SessionAsync(user);
        _test.Idp.DiscoveryAnswer = () =>
        {
            var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body.Replace("ISSUER", issuer, StringComparison.Ordinal)));
            content.Headers.TryAddWithoutValidation("Content-Type", what == "html" ? "text/html" : $"application/json; charset={charset}");
            return new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = content };
        };

        // Read now, then from what was kept of it.
        foreach (var kept in new[] { false, true })
        {
            Assert.Equal(SecondStep.NotNow, await StateAsync(user, inTransaction: kept));
            Assert.Equal("auth.owner-second-step-unknown", (await OwnerAsync(user))?.Code);
            Assert.All(await OffersAsync(user, session), offer => Assert.True(offer is { Password: false, Confirmed: false, Providers.Count: 0, NotNow.Count: 1 }, $"{offer}"));
        }

        // Once it was recognised, such an answer changes nothing.
        _test.Idp.DiscoveryAnswer = null;
        Forget();
        Assert.Equal(SecondStep.Has, await StateAsync(user));
        _test.Idp.DiscoveryAnswer = () => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body.Replace("ISSUER", issuer, StringComparison.Ordinal)) };
        Forget();
        Assert.Equal(SecondStep.Has, await StateAsync(user));
        Assert.Equal(SecondStep.Has, await StateAsync(user, inTransaction: true));
    }

    [Fact]
    public async Task Several_providers_are_asked_at_the_same_time_and_a_silent_one_not_again_soon()
    {
        string[] providers = ["keycloak", "authentik", "generic"];
        var user = await AtOtherAddressesAsync(providers);
        var session = await SessionAsync(user);
        _test.Idp.DiscoveryHangs = true;
        Assert.All(await OffersAsync(user, session), offer => Assert.True(offer is { Password: false, Providers.Count: 0, NotNow.Count: 3 }, $"{offer}"));

        // Each was asked once, by the first look only.
        Assert.Equal(3, _test.Idp.DiscoveryRequests);
        var silent = NotedAsSilent();
        Assert.True(silent == 3, $"{silent} providers were noted as not having answered in time, and it should be all 3.");

        // A save asks again at once. Here every section is saved again with it. None of them answers before all three are asked.
        _test.Idp.DiscoveryHangs = false;
        _test.Idp.AnswerDiscoveryTogether(3);
        await SaveAsync("generic", p => p.DiscoveryUrl = "https://generic.example.com/.well-known/openid-configuration", DateTime.UtcNow.AddMinutes(-30));
        await OffersAsync(user, session);
        AssertAskedTogether();
        Assert.Equal(6, _test.Idp.DiscoveryRequests);
    }

    // One after the other, the last one waits for the limit of each before it. Together they're milliseconds apart, also on a
    // busy machine. The half second is for a timer that's a little early.
    private void AssertAskedTogether()
    {
        var apart = _test.Idp.DiscoveryApart;
        Assert.True(apart is not null, $"The providers weren't all asked: the fake provider got {_test.Idp.DiscoveryRequests} requests for a discovery document in this test.");
        Assert.True(apart < StepUp.AskLimit - TimeSpan.FromSeconds(0.5),
            $"The providers were asked one after the other: the last one {apart.Value.TotalSeconds:0.0} s after the first, and the limit for all of them together is {StepUp.AskLimit.TotalSeconds:0} s.");
    }

    // How many providers the cache has as not having answered in time.
    private int NotedAsSilent() => ((MemoryCache)_test.App.Services.GetRequiredService<IMemoryCache>()).Keys.OfType<(string, string, DateTime)>().Count();

    /// <summary>Both answer after the limit, while the first is still being decided about.</summary>
    [Fact]
    public async Task An_answer_that_comes_too_late_counts_the_next_time()
    {
        string[] providers = ["keycloak", "generic"];
        var user = await AtOtherAddressesAsync(providers);
        var session = await SessionAsync(user);
        _test.Idp.DiscoveryHangs = true;
        var cache = _test.App.Services.GetRequiredService<IMemoryCache>();
        _test.Reads.Before = _ =>
        {
            // Only once both are noted as silent, which is right after the answers were taken: other reads go on during the wait.
            var late = NotedAsSilent() == providers.Length;
            foreach (var provider in late ? providers : [])
            {
                cache.Set(OidcHttp.DiscoveryKey($"https://{provider}.example.com/.well-known/openid-configuration"), JsonSerializer.Deserialize<OidcDiscovery>(Whole.Replace("ISSUER", $"https://{provider}.example.com/realm", StringComparison.Ordinal))!);
            }

            return Task.CompletedTask;
        };

        Assert.Equal((0, 2), await LinksAsync());
        _test.Reads.Before = null;
        Assert.Equal((2, 0), await LinksAsync());
        Assert.Equal(2, _test.Idp.DiscoveryRequests);

        async Task<(int, int)> LinksAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            var links = await StepUp.SecondStepLinksAsync(scope.ServiceProvider, user.Id, session, Ct);
            return (links.Counting.Count, links.NotNow.Count);
        }
    }

    [Fact]
    public async Task Somebody_with_a_code_waits_for_no_provider()
    {
        var user = await EntraAdminAsync("contoso.example");
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP", Ct);
        }

        var session = await SessionAsync(user);
        foreach (var hangs in new[] { true, false })
        {
            _test.Idp.DiscoveryHangs = hangs;
            Assert.All(await OffersAsync(user, session), offer => Assert.True(offer is { Code: true, NotNow.Count: 0 }, $"{offer}"));
            await using var scope = _test.App.Services.CreateAsyncScope();
            Assert.True((await StepUp.StatusAsync(scope.ServiceProvider, new CurrentUser(user.Id, user.Username, user.GroupId, session), Ct)).HasCode);
        }

        Assert.Equal(0, _test.Idp.DiscoveryRequests);
    }

    /// <summary>Where it takes a second step, what they confirmed at a provider earlier only counts while that's known to be theirs, which is asked for unless they have a code.</summary>
    [Theory]
    [InlineData(false, false, false, 1)]
    [InlineData(false, true, true, 1)]
    [InlineData(true, false, false, 0)]
    [InlineData(true, true, false, 0)]
    public async Task An_earlier_confirmation_at_a_provider_asks_it_only_without_a_code(bool code, bool answers, bool confirmed, int asked)
    {
        var user = await EntraAdminAsync("contoso.example");
        var session = await SessionAsync(user);
        _test.Idp.DiscoveryHangs = !answers;
        await using var scope = _test.App.Services.CreateAsyncScope();
        if (code)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP", Ct);
        }

        await SignInProof.RecordAsync(scope.ServiceProvider, session, user, SignInProof.WithSecondStep + "entra", null, Ct);

        var refused = await SignInProof.RequireAsync(AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(user.Id, user.Username, user.GroupId, session)), ConfirmGroup.Mail, null, "test", Ct, need: ConfirmNeed.SecondStep);

        Assert.Equal(confirmed, refused is null);
        Assert.Equal(asked, _test.Idp.DiscoveryRequests);
    }

    /// <summary>Nobody's second step counts, so the box looks for anybody they can sign in with: in the same wait, by the same answers.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_box_waits_once_also_for_providers_without_a_second_step(bool acceptSso)
    {
        string[] providers = ["keycloak", "generic"];
        var user = await AtOtherAddressesAsync(providers);
        await _test.WithDbAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false, AcceptSso = acceptSso }, Ct);
            var generic = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("generic"), Ct);
            generic.TrustProviderTwoFactor = false;
            await store.SaveAsync(OidcProviderSettings.SectionFor("generic"), generic, Ct);
            return true;
        });
        await SaveAgeAsync(DateTime.UtcNow.AddHours(-1));
        var session = await SessionAsync(user);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var caller = new CurrentUser(user.Id, user.Username, user.GroupId, session);

        // Neither answers before both are asked, and not for half the limit: an offer that's there by then didn't wait for them.
        // One that waits only comes without them once the limit is over, so how long it took tells that apart on a slow machine.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _test.Idp.AnswerDiscoveryTogether(2, hold.Task);
        var started = Stopwatch.GetTimestamp();
        var offer = SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct);
        await Task.WhenAny(offer, Task.Delay(StepUp.AskLimit / 2, Ct));
        var early = offer.IsCompleted && Stopwatch.GetElapsedTime(started) < StepUp.AskLimit - TimeSpan.FromSeconds(0.5);
        hold.SetResult();
        await offer;
        Assert.False(early, "The offer was there before any provider had answered and before the limit was over: it didn't wait for them.");
        AssertAskedTogether();
        Assert.Equal(2, _test.Idp.DiscoveryRequests);

        // Now that they answer, the one without a second step still isn't one. A slow machine may still be reading what the fake
        // provider said, and that mustn't take the place of these.
        var cache = scope.ServiceProvider.GetRequiredService<IMemoryCache>();
        for (var tries = 0; providers.Any(provider => OidcHttp.CachedDiscovery(cache, $"https://{provider}.example.com/.well-known/openid-configuration") is null); tries++)
        {
            Assert.True(tries < 3000, "What the fake provider answered was never kept: reading it failed.");
            await Task.Delay(20, Ct);
        }

        foreach (var provider in providers)
        {
            cache.Set(OidcHttp.DiscoveryKey($"https://{provider}.example.com/.well-known/openid-configuration"),
                JsonSerializer.Deserialize<OidcDiscovery>(Whole.Replace("ISSUER", $"https://{provider}.example.com/realm", StringComparison.Ordinal))!);
        }

        var links = await StepUp.SecondStepLinksAsync(scope.ServiceProvider, user.Id, session, Ct);
        Assert.Equal(acceptSso ? ["keycloak"] : [], links.Counting.Select(p => p.Id));
        Assert.Equal(["generic", "keycloak"], (await StepUp.LinkedProvidersAsync(scope.ServiceProvider, user.Id, session, Ct)).Select(p => p.Id).Order(StringComparer.Ordinal));
    }

    /// <summary>Settings that can't be read don't say that somebody has no second step, and a script hears that they're the reason.</summary>
    [Theory]
    [InlineData("oidc", "{", false)]
    [InlineData("oidc", """{"enabled":"perhaps"}""", false)]
    [InlineData("oidc.keycloak", "{", false)]
    [InlineData("shipDirectory", "{", false, true)]
    [InlineData("shipDirectory", "{", true)]
    [InlineData("oidc.authentik", "{", true)]
    [InlineData("known-issuer.keycloak", "{", true)]
    [InlineData("oidc", "null", false)]
    [InlineData("oidc", " null ", false)]
    [InlineData("oidc", "\tnull\t", false)]
    [InlineData("oidc", "\rnull\r", false)]
    [InlineData("oidc", "\nnull\n", false)]
    [InlineData("oidc.keycloak", "null", false)]
    [InlineData("oidc.keycloak", " \t\r\nnull \t\r\n", false)]
    [InlineData("shipDirectory", "\r\nnull\n", false, true)]
    [InlineData("shipDirectory", "null", false, true)]
    [InlineData("shipDirectory", "null", true)]
    [InlineData("oidc.keycloak", """{"enabled":true,"clientId":null,"discoveryUrl":"DISCOVERY"}""", false)]
    [InlineData("oidc", "{}", false)]
    [InlineData("oidc", """{"autoRedirect":true}""", false)]
    [InlineData("oidc", """{"enabled":true,"groupMappingMode":null}""", false)]
    [InlineData("oidc.keycloak", "{}", false)]
    [InlineData("oidc.keycloak", """{"clientId":"homeport","discoveryUrl":"DISCOVERY"}""", false)]
    [InlineData("oidc.keycloak", """{"enabled":true,"clientId":"homeport","discoveryUrl":"DISCOVERY","twoFactor":null}""", false)]
    [InlineData("oidc.keycloak", """{"enabled":true,"clientId":"homeport","discoveryUrl":"DISCOVERY","trustProviderTwoFactor":null}""", false)]
    [InlineData("oidc.keycloak", """{"enabled":true,"clientId":"homeport","discoveryUrl":"DISCOVERY"}""", true)]
    [InlineData("shipDirectory", "{}", false, true)]
    [InlineData("shipDirectory", "{}", true)]
    [InlineData("shipDirectory", """{"on":true,"issuer":null,"links":[]}""", false, true)]
    [InlineData("oidc.authentik", "null", true)]
    [InlineData("known-issuer.keycloak", "null", true)]
    public async Task Settings_that_cant_be_read_take_nobodys_second_step(string section, string json, bool has, bool localAccount = false)
    {
        if (localAccount)
        {
            await _test.AddUserAsync("emergency", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        }

        var user = await AdminAsync("keycloak", FakeIdp.Issuer, GroupLevels.Admin);
        await SaveAsync("keycloak");
        Assert.Equal(SecondStep.Has, await StateAsync(user));
        await _test.WithDbAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
            db.Settings.Add(new SettingsSection { Name = section, Json = json.Replace("DISCOVERY", FakeIdp.DiscoveryUrl, StringComparison.Ordinal), Updated = DateTime.UtcNow.AddHours(-1) });
            return await db.SaveChangesAsync(Ct);
        });

        Assert.Equal(has ? SecondStep.Has : SecondStep.NotNow, await StateAsync(user));
        Assert.Equal(has ? null : (409, "settings.unreadable"), await OwnerAsync(user) is { } refused ? (refused.Status, refused.Code) : ((int, string?)?)null);
        foreach (var offer in await OffersAsync(user, await SessionAsync(user)))
        {
            Assert.True(offer is { Password: false, Confirmed: false } && offer.Providers.Count == (has ? 1 : 0), $"{offer}");
        }
    }

    [Fact]
    public async Task Once_the_provider_answers_it_decides()
    {
        var user = await EntraAdminAsync("contoso.example");
        _test.Idp.DiscoveryDown = true;
        Assert.Equal(SecondStep.NotNow, await StateAsync(user));

        // HomePort doesn't ask again right after a failure.
        _test.Idp.DiscoveryDown = false;
        Forget();
        Assert.Equal(SecondStep.Has, await StateAsync(user));

        // Somebody else's now, by its own document: their link is to another one, also when it's down again.
        await SaveAsync("entra", p => p.TenantId = "other.example", DateTime.UtcNow.AddHours(-1));
        _test.Idp.TokenIssuer = "https://login.microsoftonline.com/0a1b2c3d-0000-4000-8000-00000000ffff/v2.0";
        Assert.Equal(SecondStep.None, await StateAsync(user));
        Assert.Equal("auth.owner-second-step", (await OwnerAsync(user))?.Code);
        _test.Idp.DiscoveryDown = true;
        Forget();
        Assert.Equal(SecondStep.None, await StateAsync(user));
        Assert.True((await OffersAsync(user, await SessionAsync(user)))[0].Password);
    }

    [Fact]
    public async Task With_several_providers_a_password_does_only_when_the_unclear_one_is_all_they_have()
    {
        string[] states = ["none", "clear", "unclear", "not now"], providers = ["keycloak", "authentik", "generic"];
        var user = await _test.AddUserAsync("alice", GroupLevels.Admin, change: u => u.PasswordHash = "made-up");
        foreach (var provider in providers)
        {
            await SaveAsync(provider);
        }

        foreach (var (one, two, three) in from one in states from two in states from three in states select (one, two, three))
        {
            var (session, of) = (await SessionAsync(user), new Dictionary<string, string> { [providers[0]] = one, [providers[1]] = two, [providers[2]] = three });
            await _test.WithDbAsync(db => db.ExternalLogins.ExecuteDeleteAsync(Ct));
            await SaveAgeAsync(DateTime.UtcNow.AddHours(-1));
            foreach (var (provider, state) in of.Where(p => p.Value != "none"))
            {
                await _test.WithDbAsync(async db =>
                {
                    db.ExternalLogins.Add(new ExternalLogin { Provider = provider, Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-2) });
                    return await db.SaveChangesAsync(Ct);
                });
                if (state == "not now")
                {
                    await _test.WithDbAsync(db => db.Settings.Where(s => s.Name == OidcProviderSettings.SectionFor(provider)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddMinutes(1)), Ct));
                }
                else if (state == "unclear")
                {
                    await using var scope = _test.App.Services.CreateAsyncScope();
                    await SignInProof.RememberUnclearAsync(scope.ServiceProvider, new CurrentUser(user.Id, user.Username, user.GroupId, session), provider, FakeIdp.Issuer, forOwn: false, Ct);
                }
            }

            var offer = (await OffersAsync(user, session))[1];

            var counting = of.Where(p => p.Value is "clear" or "unclear").Select(p => p.Key).ToList();
            Assert.True(offer.Password == (of.Values.Where(state => state != "none").ToList() is [] or ["unclear"]), $"{one}, {two}, {three}: {offer}");
            // A second step at one that can show it goes on working, whatever the others are, and those that can't be used are named.
            Assert.Equal(counting.Order(), offer.Providers.Select(p => p.Id).Order());
            Assert.Equal(of.Where(p => p.Value == "not now").Select(p => p.Key).Order(), offer.NotNow.Select(p => p.Id).Order());
            Assert.Equal(of.ContainsValue("not now") || counting.Count > 0, offer.SecondStep);
        }
    }

    [Fact]
    public async Task An_unclear_provider_still_lets_them_set_up_a_code_while_the_other_one_is_gone()
    {
        var user = await _test.AddUserAsync("alice", GroupLevels.Admin, change: u => u.PasswordHash = "made-up");
        foreach (var provider in new[] { "keycloak", "authentik" })
        {
            await SaveAsync(provider);
            await _test.WithDbAsync(async db =>
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = provider, Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-2) });
                return await db.SaveChangesAsync(Ct);
            });
        }

        await _test.WithDbAsync(db => db.Settings.Where(s => s.Name == OidcProviderSettings.SectionFor("authentik")).ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddMinutes(1)), Ct));
        var caller = new CurrentUser(user.Id, user.Username, user.GroupId, await SessionAsync(user));
        await using var scope = _test.App.Services.CreateAsyncScope();
        await SignInProof.RememberUnclearAsync(scope.ServiceProvider, caller, "keycloak", FakeIdp.Issuer, forOwn: false, Ct);

        // The box doesn't take the password, and names the one to sign in at and the one that's gone.
        var box = await SignInProof.OfferForPageAsync(scope.ServiceProvider, caller, ConfirmNeed.Any, Ct);
        Assert.True(box is { Password: false, Code: false, Unclear: not null, Providers: [{ Id: "keycloak" }], NotNow: [{ Id: "authentik" }] }, $"{box}");

        // On their account page that sign-in does, and with the code the box goes on.
        Assert.Equal(["keycloak"], (await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct)).Providers.Select(p => p.Id));
        await SignInProof.RememberUnclearAsync(scope.ServiceProvider, caller, "keycloak", FakeIdp.Issuer, forOwn: true, Ct);
        Assert.True((await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct)).Confirmed);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP", Ct);
        Assert.True((await SignInProof.OfferForPageAsync(scope.ServiceProvider, caller, ConfirmNeed.SecondStep, Ct))!.Code);
    }

    [Fact]
    public async Task The_last_link_that_can_confirm_stays_while_it_cant_be_used()
    {
        var user = await EntraAdminAsync("contoso.example");
        var session = await SessionAsync(user);
        _test.Idp.DiscoveryDown = true;
        var link = await _test.WithDbAsync(db => db.ExternalLogins.Select(l => l.Id).SingleAsync(Ct));

        var error = await OidcAdminActions.RemoveLinkAsync(
            _test.Scopes, new CurrentUser(user.Id, user.Username, user.GroupId, session), link, Ct, confirmedStamp: await _test.StampAsync(user.Id));

        Assert.StartsWith("This is your last way to confirm changes", error, StringComparison.Ordinal);
        Assert.True(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Changing_what_counts_as_a_second_step_is_confirmed_with_what_counted_before()
    {
        var user = await AdminAsync("keycloak", FakeIdp.Issuer, GroupLevels.Admin);
        await SaveAsync("keycloak");
        var session = await SessionAsync(user);
        var caller = new CurrentUser(user.Id, user.Username, user.GroupId, session);

        async Task<AdminError?> TurnOffAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            return await StepUpAdmin.SaveAsync(AdminCall.ForPage(scope.ServiceProvider, caller), new StepUpSettings { AcceptSso = false }, null, Ct);
        }

        async Task ConfirmAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await SignInProof.RememberAsync(scope.ServiceProvider, caller, "keycloak", FakeIdp.Issuer, secondStep: true, DateTime.UtcNow, forOwn: false, Ct);
        }

        Assert.Equal("stepup.needs-2fa", (await TurnOffAsync())?.Code);
        var offer = (await OffersAsync(user, session))[1];
        Assert.True(offer is { Password: false, Providers: [{ Id: "keycloak" }] }, $"{offer}");

        // What was confirmed for the change before doesn't do again.
        await ConfirmAsync();
        Assert.Null(await TurnOffAsync());
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            Assert.False((await StepUp.SettingsAsync(scope.ServiceProvider, Ct)).AcceptSso);
            Assert.Equal("stepup.needs-2fa", (await StepUpAdmin.SaveAsync(AdminCall.ForPage(scope.ServiceProvider, caller), new StepUpSettings(), null, Ct))?.Code);
        }

        // In a session from before, it isn't as if they never had one. A new one goes by what counts now.
        await _test.WithDbAsync(db => db.Settings.Where(s => s.Name == StepUpSettings.Section).ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow), Ct));
        foreach (var old in await OffersAsync(user, session))
        {
            Assert.True(old is { Password: false, Confirmed: false, Providers.Count: 0 }, $"{old}");
            Assert.Contains("What counts as a second step was changed after you signed in", old.Missing, StringComparison.Ordinal);
        }

        await SaveAgeAsync(DateTime.UtcNow.AddHours(-1));
        Assert.True((await OffersAsync(user, await SessionAsync(user)))[0].Password);

        Assert.Equal([StepUpAdmin.WeakenAction], await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action.StartsWith("stepup.")).Select(a => a.Action).ToListAsync(Ct)));
    }

    [Fact]
    public async Task The_account_page_says_why_and_what_helps()
    {
        var user = await AdminAsync("keycloak", FakeIdp.Issuer, GroupLevels.Admin);
        await SaveAsync("keycloak");
        using var client = await _test.SignedInClientAsync(user);
        await SaveAsync("keycloak", p => p.Name = "Our sign-in", DateTime.UtcNow.AddMinutes(1));

        var page = System.Net.WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct));

        Assert.Contains("Confirm it's you first. Our sign-in was changed or switched off after you signed in", page, StringComparison.Ordinal);
        Assert.DoesNotContain("totp-start-password", page, StringComparison.Ordinal);
    }

    private async Task<User> EntraAdminAsync(string tenant)
    {
        _test.Idp.TokenIssuer = TenantIssuer;
        var user = await AdminAsync("entra", TenantIssuer, GroupLevels.Admin);
        await SaveAsync("entra", p => p.TenantId = tenant, DateTime.UtcNow.AddHours(-1));
        return user;
    }

    // Linked two days ago, so every save here came after it.
    private async Task<User> AdminAsync(string provider, string issuer, int level)
    {
        var user = await _test.AddUserAsync("alice", level, change: u => u.PasswordHash = "made-up");
        await _test.WithDbAsync(db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = provider, Issuer = issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-2) });
            return db.SaveChangesAsync(Ct);
        });
        return user;
    }

    private async Task SaveAsync(string provider, Action<OidcProviderSettings>? change = null, DateTime? saved = null, bool allOn = true)
    {
        await _test.ConfigureAsync(provider, provider: p =>
        {
            p.DiscoveryUrl = provider == "entra" ? string.Empty : p.DiscoveryUrl;
            change?.Invoke(p);
        }, global: s => s.Enabled = allOn);
        await SaveAgeAsync(saved ?? DateTime.UtcNow.AddHours(-1));
    }

    private Task<int> SaveAgeAsync(DateTime saved) => _test.WithDbAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, saved), Ct));

    // Signed in a minute ago with the password.
    private async Task<string> SessionAsync(User user)
    {
        var (id, now) = (Guid.NewGuid().ToString("N"), DateTime.UtcNow);
        await _test.WithDbAsync(db =>
        {
            db.Sessions.Add(new Session { Id = id, UserId = user.Id, Created = now.AddMinutes(-1), LastSeen = now, Expires = now.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });
        return id;
    }

    // Linked to each of these, at addresses that don't say whose they are, so only an answer does.
    private async Task<User> AtOtherAddressesAsync(string[] providers)
    {
        var user = await _test.AddUserAsync("alice", GroupLevels.Admin, change: u => u.PasswordHash = "made-up");
        foreach (var provider in providers)
        {
            await SaveAsync(provider, p => p.DiscoveryUrl = $"https://{provider}.example.com/.well-known/openid-configuration");
            await _test.WithDbAsync(db =>
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = provider, Issuer = $"https://{provider}.example.com/realm", Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-2) });
                return db.SaveChangesAsync(Ct);
            });
        }

        return user;
    }

    private void Forget() => ((MemoryCache)_test.App.Services.GetRequiredService<IMemoryCache>()).Clear();

    private async Task<SecondStep> StateAsync(User user, bool inTransaction = false)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await using var transaction = inTransaction ? await scope.ServiceProvider.GetRequiredService<HomePortDb>().Database.BeginTransactionAsync(Ct) : null;
        return await StepUp.SecondStepAsync(scope.ServiceProvider, user.Id, Ct);
    }

    // What a script's token of theirs is told.
    private async Task<AdminError?> OwnerAsync(User user)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await SignInChanges.CheckOwnerAsync(new AdminCall(scope.ServiceProvider, new CurrentUser(user.Id, user.Username, user.GroupId, null), AdminVia.Token(1, "script")), Ct);
    }

    // On their own account page, and in the box for every kind of change.
    private async Task<List<SignInProofOffer>> OffersAsync(User user, string session)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var caller = new CurrentUser(user.Id, user.Username, user.GroupId, session);
        List<SignInProofOffer> offers = [await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct)];
        foreach (var need in Enum.GetValues<ConfirmNeed>())
        {
            offers.Add((await SignInProof.OfferForPageAsync(scope.ServiceProvider, caller, need, Ct, justNow: true))!);
        }

        return offers;
    }
}
