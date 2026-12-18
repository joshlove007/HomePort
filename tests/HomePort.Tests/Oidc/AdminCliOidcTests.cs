using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Oidc;

/// <summary>
/// <c>admin link-oidc</c> against a fake identity provider: the stored issuer is the discovery document's own, so the
/// person's next sign-in finds the link.
/// </summary>
public sealed class AdminCliOidcTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task An_issuer_with_a_trailing_slash_is_stored_as_the_provider_says_and_sign_in_finds_the_link()
    {
        // Authentik's issuer ends in a slash; the discovery URL's prefix doesn't.
        const string issuer = "https://idp.test/application/o/homeport/";
        _test.Idp.TokenIssuer = issuer;
        await _test.ConfigureAsync("authentik", provider: p => p.DiscoveryUrl = issuer + ".well-known/openid-configuration");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);

        var (code, output) = await RunAsync("link-oidc", "root", "authentik", "sub-root");

        Assert.Equal(0, code);
        Assert.Contains($"issuer {issuer},", output, StringComparison.Ordinal);
        await AssertSignsInAsAsync(root, "authentik", new() { ["sub"] = "sub-root", ["preferred_username"] = "someone-else" }, issuer);
    }

    [Fact]
    public async Task An_upper_case_entra_tenant_in_the_discovery_url_still_stores_entras_issuer()
    {
        const string tenant = "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE";
        var issuer = $"https://idp.test/{tenant.ToLowerInvariant()}/v2.0";
        _test.Idp.TokenIssuer = issuer;
        await _test.ConfigureAsync("entra", provider: p =>
        {
            p.TenantId = tenant;
            p.DiscoveryUrl = $"https://idp.test/{tenant}/v2.0/.well-known/openid-configuration";
        });
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);

        Assert.Equal(0, (await RunAsync("link-oidc", "root", "entra", "o-root")).Code);

        await AssertSignsInAsAsync(root, "entra", new() { ["sub"] = "s-root", ["oid"] = "o-root", ["tid"] = tenant.ToLowerInvariant(), ["preferred_username"] = "someone@example.test" }, issuer);
    }

    [Fact]
    public async Task Without_a_readable_discovery_document_it_asks_for_the_issuer_and_uses_that_verbatim()
    {
        await _test.ConfigureAsync("keycloak", provider: p => p.DiscoveryUrl = "https://idp.test/no-such-document");
        await _test.ConfigureAsync("synology", provider: p => p.DiscoveryUrl = "http://nas.example.test/.well-known/openid-configuration");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);

        var unreadable = await RunAsync("link-oidc", "root", "keycloak", "sub-root");
        var plainHttp = await RunAsync("link-oidc", "root", "synology", "sub-root");

        Assert.Equal(1, unreadable.Code);
        Assert.Contains("--issuer", unreadable.Output, StringComparison.Ordinal);
        Assert.Equal(1, plainHttp.Code);
        Assert.Contains("https", plainHttp.Output, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));

        Assert.Equal(0, (await RunAsync("link-oidc", "root", "keycloak", "sub-root", "--issuer", "https://Issuer.example.test/realm/")).Code);
        var link = await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct));
        Assert.Equal(("keycloak", "https://Issuer.example.test/realm/", "sub-root", root.Id), (link.Provider, link.Issuer, link.Subject, link.UserId));
    }

    [Fact]
    public async Task Unlink_and_list_admins_count_a_link_sign_in_would_accept()
    {
        await _test.ConfigureAsync("keycloak");
        await _test.ConfigureAsync("authentik");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "k-root", UserId = root.Id, Linked = DateTime.UtcNow });
            db.ExternalLogins.Add(new ExternalLogin { Provider = "authentik", Issuer = FakeIdp.Issuer, Subject = "a-root", UserId = root.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });

        // Nothing has signed in yet, so the command reads the discovery documents itself.
        Assert.Contains("can sign in yes", (await RunAsync("list-admins")).Output, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync("unlink", "root", "keycloak")).Code);
        Assert.Equal(1, (await RunAsync("unlink", "root", "authentik")).Code);
    }

    [Fact]
    public async Task The_subject_is_stored_exactly_as_given()
    {
        await _test.ConfigureAsync("keycloak");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);

        Assert.Equal(1, (await RunAsync("link-oidc", "root", "keycloak", "   ")).Code);
        Assert.Equal(0, (await RunAsync("link-oidc", "root", "keycloak", " alice ")).Code);

        var link = await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct));
        Assert.Equal((" alice ", root.Id), (link.Subject, link.UserId));
    }

    [Fact]
    public async Task Identities_linked_elsewhere_second_links_and_unknown_providers_are_refused()
    {
        await _test.ConfigureAsync("keycloak");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        await _test.AddUserAsync("other", GroupLevels.User);
        Assert.Equal(0, (await RunAsync("link-oidc", "root", "keycloak", "sub-root")).Code);

        Assert.Equal(1, (await RunAsync("link-oidc", "other", "keycloak", "sub-root")).Code);
        Assert.Equal(1, (await RunAsync("link-oidc", "root", "keycloak", "sub-another")).Code);
        Assert.Equal(1, (await RunAsync("link-oidc", "other", "nonsense", "sub-other")).Code);

        var link = await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct));
        Assert.Equal((FakeIdp.Issuer, root.Id), (link.Issuer, link.UserId));
        Assert.Equal("admin-cli.refused", (await _test.WithDbAsync(db => db.AuditLog.OrderBy(a => a.Id).LastAsync(Ct))).Action);
    }

    private async Task AssertSignsInAsAsync(User user, string providerId, Dictionary<string, object> claims, string issuer)
    {
        Assert.Equal(issuer, (await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(l => l.UserId == user.Id, Ct))).Issuer);
        _test.Idp.Claims = claims;
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client, providerId);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(user.Id, Assert.Single(_test.SignIns).User.Id);
    }

    private async Task<(int Code, string Output)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        var code = await AdminCommands.RunAsync(AdminCommands.Parse(args)!, _test.App.Services, TextReader.Null, output);
        return (code, output.ToString());
    }
}
