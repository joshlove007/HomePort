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
