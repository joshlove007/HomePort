using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>The sign-in page with single sign-on: its buttons, layout and auto-redirect (docs/spec/auth-and-sso.md §6.3).</summary>
public sealed class SignInPageTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    public SignInPageTests()
    {
        // Someone has an account, so /signin is the sign-in page rather than a fresh install's first-run card.
        using var scope = _test.Scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.Users.Add(new User { Username = "someone", GroupId = GroupLevels.User, Created = DateTime.UtcNow });
        db.SaveChanges();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task An_enabled_provider_shows_its_button_above_the_password_form()
    {
        using var client = _test.Client();
        var before = await PageAsync(client, "/signin");
        Assert.DoesNotContain("Sign in with Keycloak", before, StringComparison.Ordinal);
        Assert.DoesNotContain("<details id=\"local\"", before, StringComparison.Ordinal);

        await _test.ConfigureAsync("keycloak");
        var page = await PageAsync(client, "/signin?rd=/tabs");

        Assert.Contains("Sign in with Keycloak", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/api/v2/oidc/keycloak/authorize?rd=%2Ftabs\"", page, StringComparison.Ordinal);
        // The sign-in page's default layout, SSO first with the password form folded away.
        Assert.Contains("<details id=\"local\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-auto-redirect", page, StringComparison.Ordinal);
        // One filled button, the provider's; the password form's is outlined.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "class=\"hp-button[\" ]"));
        Assert.Contains("class=\"hp-button hp-signin-sso-button\" href=\"/api/v2/oidc/keycloak/authorize", page, StringComparison.Ordinal);
        Assert.Contains("<button type=\"submit\" class=\"hp-signin-secondary\">Sign in</button>", page, StringComparison.Ordinal);
        // Nothing grabs focus from the folded-away form.
        Assert.DoesNotContain("autofocus", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_layout_is_classic_while_no_provider_is_usable()
    {
        await _test.ConfigureAsync("keycloak", global: g => g.Enabled = false);
        await SaveAsync(SigninSettings.Section, new SigninSettings { Layout = SigninSettings.LayoutSsoOnly });
        using var client = _test.Client();

        var page = await PageAsync(client, "/signin");

        Assert.DoesNotContain("Sign in with Keycloak", page, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"local\"", page, StringComparison.Ordinal);
        Assert.Contains("name=\"Password\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sso_only_hides_the_password_form_until_asked_for()
    {
        await _test.ConfigureAsync("keycloak");
        await SaveAsync(SigninSettings.Section, new SigninSettings { Layout = SigninSettings.LayoutSsoOnly });
        using var client = _test.Client();

        Assert.Contains("<div id=\"local\" class=\"hp-signin-local\" hidden", await PageAsync(client, "/signin"), StringComparison.Ordinal);
        var asked = await PageAsync(client, "/signin?local=1");
        Assert.DoesNotContain("hidden", LocalBlock(asked), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_redirect_sends_a_fresh_page_on_to_the_provider_unless_bypassed()
    {
        await _test.ConfigureAsync("keycloak", global: g => (g.AutoRedirect, g.AutoRedirectProvider) = (true, "keycloak"));
        using var client = _test.Client();

        Assert.Contains("data-auto-redirect=\"/api/v2/oidc/keycloak/authorize\"", await PageAsync(client, "/signin"), StringComparison.Ordinal);
        Assert.Contains("data-auto-redirect=\"/api/v2/oidc/keycloak/authorize?rd=%2Ftabs\"", await PageAsync(client, "/signin?rd=/tabs"), StringComparison.Ordinal);
        // ?local=1 shows the password form instead (#local and #noredirect are the browser's, in signin.js).
        Assert.DoesNotContain("data-auto-redirect", await PageAsync(client, "/signin?local=1"), StringComparison.Ordinal);

        // Right after signing out the browser stays on the page instead of signing straight back in.
        using var signedIn = await _test.SignedInClientAsync(await _test.AddUserAsync("alice", GroupLevels.User));
        using (var signOut = await signedIn.GetAsync(new Uri("/test/signout", UriKind.Relative), Ct))
        {
            Assert.Contains(SigninFixture.SetCookies(signOut), c => c.StartsWith(OidcSetup.NoRedirectCookie + "=1", StringComparison.Ordinal));
        }

        Assert.DoesNotContain("data-auto-redirect", await PageAsync(signedIn, "/signin"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_redirect_needs_its_provider_to_be_usable()
    {
        await _test.ConfigureAsync("keycloak", global: g => (g.AutoRedirect, g.AutoRedirectProvider) = (true, "synology"));
        using var client = _test.Client();

        var page = await PageAsync(client, "/signin");

        Assert.Contains("Sign in with Keycloak", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-auto-redirect", page, StringComparison.Ordinal);
    }

    private static async Task<string> PageAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static string LocalBlock(string page)
    {
        var start = page.IndexOf("id=\"local\"", StringComparison.Ordinal);
        return page[start..page.IndexOf('>', start)];
    }

    private async Task SaveAsync<T>(string section, T value)
        where T : class
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, value, Ct);
    }
}
