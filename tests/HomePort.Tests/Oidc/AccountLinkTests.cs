using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>The account page's "Linked sign-ins": anyone links and unlinks their own, by the admin page's rules.</summary>
public sealed partial class AccountLinkTests : IDisposable
{
    private const string Totp32 = "JBSWY3DPEHPK3PXP";
    private const string Page = "/account/security";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Someone_links_a_sign_in_and_unlinks_it_again()
    {
        await _test.ConfigureAsync();
        var user = await _test.AddUserAsync("bob", GroupLevels.User, change: u => u.PasswordHash = UserRules.HashPassword(u, "Correct-horse-1"));
        using var client = await _test.SignedInClientAsync(user);
        Assert.Contains("Link my account", await PageAsync(client), StringComparison.Ordinal);

        using var done = await LinkAsync(client);

        Assert.Equal(Page + "?signin=linked&provider=keycloak#sign-ins", done.Headers.Location!.OriginalString);
        Assert.Equal([(user.Id, "keycloak")], await LinksAsync());
        var linked = await PageAsync(client, done.Headers.Location.OriginalString);
        Assert.Contains("is linked. You can sign in with it from now on.", linked, StringComparison.Ordinal);
        Assert.DoesNotContain("Link my account", linked, StringComparison.Ordinal);

        using var unlinked = await PostAsync(client, AccountLinkEndpoints.UnlinkPath);

        Assert.Equal(Page + "?signin=unlinked&provider=keycloak#sign-ins", unlinked.Headers.Location!.OriginalString);
        Assert.Empty(await LinksAsync());
        Assert.Equal($"User {user.Id} 'bob': keycloak", await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == "user.links-removed").Select(a => a.Detail).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Both_forms_need_the_pages_token_and_a_provider_that_is_on()
    {
        await _test.ConfigureAsync();
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);

        foreach (var path in new[] { AccountLinkEndpoints.LinkPath, AccountLinkEndpoints.UnlinkPath })
        {
            using var forged = await client.PostAsync(new Uri(path, UriKind.Relative), new FormUrlEncodedContent([new("provider", "keycloak")]), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        }

        using var off = await PostAsync(client, AccountLinkEndpoints.LinkPath, "google");
        Assert.Contains("signin=unavailable", off.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_only_way_to_sign_in_cant_be_unlinked()
    {
        await _test.ConfigureAsync();
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);
        using var done = await LinkAsync(client);

        using var refused = await PostAsync(client, AccountLinkEndpoints.UnlinkPath);

        Assert.Single(await LinksAsync());
        Assert.Contains("is your only way to sign in, so it stays linked. Set a password or link another sign-in first.",
            await PageAsync(client, refused.Headers.Location!.OriginalString), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unlinking_only_touches_your_own_link_an_admins_too()
    {
        await _test.ConfigureAsync();
        var bob = await _test.AddUserAsync("bob", GroupLevels.User);
        using var bobs = await _test.SignedInClientAsync(bob);
        using var done = await LinkAsync(bobs);
        var ann = await _test.AddUserAsync("ann", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(ann);

        using var response = await PostAsync(client, AccountLinkEndpoints.UnlinkPath);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal([(bob.Id, "keycloak")], await LinksAsync());
    }

    [Fact]
    public async Task An_admin_with_a_code_confirms_first()
    {
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), Totp32, Ct);
        }

        using var client = await _test.SignedInClientAsync(admin);

        using var asked = await PostAsync(client, AccountLinkEndpoints.LinkPath);
        Assert.Contains("signin=confirm&provider=keycloak", asked.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Contains("id=\"sign-ins-code\"", await PageAsync(client, asked.Headers.Location.OriginalString), StringComparison.Ordinal);

        using var wrong = await PostAsync(client, AccountLinkEndpoints.LinkPath, code: "000000x");
        Assert.Contains("signin=code", wrong.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Contains("That code didn't work.", await PageAsync(client, wrong.Headers.Location.OriginalString), StringComparison.Ordinal);
        Assert.Empty(await LinksAsync());

        using var done = await LinkAsync(client, Totp.Code(Totp32, Totp.StepAt(DateTimeOffset.UtcNow)));
        Assert.Equal([(admin.Id, "keycloak")], await LinksAsync());
    }

    [Fact]
    public async Task A_link_that_fails_at_the_provider_leads_back_to_the_account_page()
    {
        await _test.ConfigureAsync();
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);
        var authorize = await StartAsync(client);
        var state = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();

        using var cancelled = await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?error=access_denied&state={state}", UriKind.Relative), Ct);

        Assert.Contains("href=\"/account/security#sign-ins\"", await cancelled.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_section_is_hidden_with_nothing_to_link()
    {
        var user = await _test.AddUserAsync("bob", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(user);

        Assert.DoesNotContain("Linked sign-ins", await PageAsync(client), StringComparison.Ordinal);
    }

    private async Task<HttpResponseMessage> LinkAsync(HttpClient client, string? code = null)
    {
        var authorize = await StartAsync(client, code);
        var approved = _test.Idp.Approve(authorize);
        var state = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
        return await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={approved}&state={state}", UriKind.Relative), Ct);
    }

    // The button, then the page that goes on by itself, up to the provider's address.
    private static async Task<Uri> StartAsync(HttpClient client, string? code = null)
    {
        using var posted = await PostAsync(client, AccountLinkEndpoints.LinkPath, code: code);
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        var next = WebUtility.HtmlDecode(Refresh().Match(await posted.Content.ReadAsStringAsync(Ct)).Groups[1].Value);
        Assert.StartsWith("/oidc/keycloak/link?", next, StringComparison.Ordinal);
        using var link = await client.GetAsync(new Uri(next, UriKind.Relative), Ct);
        Assert.StartsWith(FakeIdp.Issuer, link.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
        return link.Headers.Location;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string provider = "keycloak", string? code = null)
    {
        var token = WebUtility.HtmlDecode(AntiforgeryToken().Match(await client.GetStringAsync(new Uri(Page, UriKind.Relative), Ct)).Groups[1].Value);
        return await client.PostAsync(new Uri(path, UriKind.Relative),
            new FormUrlEncodedContent([new("__RequestVerificationToken", token), new("provider", provider), new("code", code ?? string.Empty)]), Ct);
    }

    private static async Task<string> PageAsync(HttpClient client, string path = Page) =>
        WebUtility.HtmlDecode(await client.GetStringAsync(new Uri(path, UriKind.Relative), Ct));

    private Task<List<(int, string)>> LinksAsync() =>
        _test.WithDbAsync(async db => (await db.ExternalLogins.Select(l => new { l.UserId, l.Provider }).ToListAsync(Ct)).ConvertAll(l => (l.UserId, l.Provider)));

    [GeneratedRegex("http-equiv=\"refresh\" content=\"0;url=([^\"]+)\"")]
    private static partial Regex Refresh();

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
