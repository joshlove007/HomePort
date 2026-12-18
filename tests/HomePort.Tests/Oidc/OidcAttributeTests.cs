using System.Net;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

public sealed class OidcAttributeTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Each_sign_in_copies_the_mapped_claims_and_unverified_addresses_are_left_alone()
    {
        await _test.ConfigureAsync(provider: p => p.Attributes.OtherEmails = ["alt_mails"]);
        _test.Idp.Claims = Person("Kay Cee", "kc@example.test", verified: true);

        await SignInAsync();
        var first = await UserAsync("kc-user");
        _test.Idp.Claims = Person("Kay C. Renamed", "kc.unverified@example.test", verified: false);
        await SignInAsync();
        var second = await UserAsync("kc-user");

        Assert.Equal(("Kay Cee", "kc-user", "kc@example.test", "kay.alt@example.test"), (first.DisplayName, first.PrincipalName, first.Email, first.OtherEmails));
        Assert.Equal("Kay C. Renamed", second.DisplayName);
        Assert.Equal("kc@example.test", second.Email);
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.UserId == first.Id && a.Action == "user.attributes" && a.Detail!.Contains("from Keycloak"), Ct)));
    }

    [Fact]
    public async Task A_provider_that_doesnt_vouch_for_names_only_gives_the_display_name()
    {
        await _test.ConfigureAsync("generic");
        _test.Idp.Claims = Person("Gen One", "gen@example.test", verified: true);
        await SignInAsync("generic");
        _test.Idp.Claims = Person("Gen Two", "gen.changed@example.test", verified: true);

        await SignInAsync("generic");

        var user = await UserAsync("kc-user");
        Assert.Equal(("Gen Two", null, "gen@example.test"), (user.DisplayName, user.PrincipalName, user.Email));
    }

    [Fact]
    public async Task A_mapped_short_name_claim_names_new_accounts_and_admins_claims_are_kept_for_the_preview()
    {
        await _test.ConfigureAsync(provider: p => p.Attributes.Username = "nickname");
        _test.Idp.Claims = Person("Nick", "nick@example.test", verified: true);
        _test.Idp.Claims["nickname"] = "kc-nick";

        await SignInAsync();
        var user = await UserAsync("kc-nick");
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Ct));
        await SignInAsync();

        var kept = _test.App.Services.GetRequiredService<IdentityPreviews>().LastClaims(user.Id, "keycloak");
        Assert.NotNull(kept);
        Assert.Equal("kc-nick", kept.Value.Claims.GetProperty("nickname").GetString());
        Assert.False(kept.Value.Claims.TryGetProperty("nonce", out _));
    }

    private static Dictionary<string, object> Person(string name, string email, bool verified) => new()
    {
        ["sub"] = "sub-kc",
        ["preferred_username"] = "kc-user",
        ["name"] = name,
        ["email"] = email,
        ["email_verified"] = verified,
        ["alt_mails"] = new[] { "Kay.Alt@example.test", email },
    };

    private async Task SignInAsync(string provider = "keycloak")
    {
        using var client = _test.Client();
        using var response = await _test.SignInAsync(client, provider);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private Task<User> UserAsync(string username) =>
        _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == username, Ct));
}
