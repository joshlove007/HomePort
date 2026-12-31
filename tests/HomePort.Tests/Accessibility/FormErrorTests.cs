using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components;
using HomePort.Web.Components.Portal;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;

namespace HomePort.Tests.Accessibility;

/// <summary>A refused form puts focus on the field to fix and ties the message to it; loading bars have a name.</summary>
public sealed class FormErrorTests : IClassFixture<SigninFixture>
{
    private const string Password = "Old-horse-battery-1";
    private static readonly Uri SecurityPage = new("/account/security", UriKind.Relative);

    private readonly SigninFixture _fixture;

    public FormErrorTests(SigninFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void Without_an_error_only_the_first_field_takes_focus_and_hints_stay()
    {
        Assert.Equal(new() { ["aria-describedby"] = "hint", ["autofocus"] = true }, FormError.Attributes(null, "name", "hint", first: true));
        Assert.Equal(new() { ["aria-describedby"] = "hint" }, FormError.Attributes(null, "email", "hint"));
        Assert.Empty(FormError.Attributes(null, "email"));
    }

    [Fact]
    public void The_field_to_fix_takes_focus_from_the_first_one_and_reads_the_error_before_its_hint()
    {
        var error = new FormError("form-error", "That address is taken.", "email");

        Assert.Equal(new() { ["aria-describedby"] = "hint" }, FormError.Attributes(error, "name", "hint", first: true));
        Assert.Equal(new() { ["aria-describedby"] = "form-error hint", ["aria-invalid"] = "true", ["autofocus"] = true }, FormError.Attributes(error, "email", "hint"));
    }

    [Fact]
    public void An_error_about_no_field_is_read_with_the_first_one_which_isnt_called_wrong()
    {
        var error = new FormError("form-error", "Too many attempts.");

        Assert.Equal(new() { ["aria-describedby"] = "form-error", ["autofocus"] = true }, FormError.Attributes(error, "name", first: true));
        Assert.Empty(FormError.Attributes(error, "email"));
    }

    [Fact]
    public void The_message_takes_focus_only_when_no_field_is_to_blame()
    {
        Assert.Equal(new() { ["tabindex"] = "-1", ["autofocus"] = true }, new FormError("form-error", "Too many attempts.").MessageAttributes());
        Assert.Empty(new FormError("form-error", "That address is taken.", "email").MessageAttributes());
    }

    [Theory]
    [InlineData("Wrong-guess-1", "New-staple-correct-2", "password-current", "password-error")]
    [InlineData(Password, "Different-pass-9", "password-new", "password-error password-rules")]
    public async Task A_refused_password_change_points_at_the_password_to_fix(string current, string confirm, string field, string describedBy)
    {
        await UseAsync();
        var user = await _fixture.AddUserAsync($"a11y-{Guid.NewGuid():N}"[..20], Password);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var before = await client.GetStringAsync(SecurityPage, Cancel);

        using var response = await SigninFixture.PostFormAsync(client, SigninFixture.NewIp(), SecurityPage, before, "password-change",
            ("CurrentPassword", current), ("NewPassword", "New-staple-correct-2"), ("ConfirmPassword", confirm));
        var page = await response.Content.ReadAsStringAsync(Cancel);

        Assert.DoesNotContain("autofocus", before, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-invalid", before, StringComparison.Ordinal);
        Assert.Matches("role=\"alert\" id=\"password-error\"", page);
        Assert.Matches($"<input id=\"{field}\"[^>]* aria-describedby=\"{describedBy}\" aria-invalid=\"true\" autofocus", page);
        Assert.Equal(1, Regex.Count(page, " autofocus"));
        Assert.Equal(1, Regex.Count(page, "aria-invalid"));
    }

    [Fact]
    public async Task A_refused_profile_change_points_at_the_name_to_fix()
    {
        await UseAsync();
        await _fixture.AddUserAsync("a11y-taken-name", Password);
        var user = await _fixture.AddUserAsync("a11y-profile", Password);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var account = new Uri("/account", UriKind.Relative);

        using var response = await SigninFixture.PostFormAsync(client, SigninFixture.NewIp(), account, await client.GetStringAsync(account, Cancel), "profile-details",
            ("DisplayName", "Someone"), ("PrincipalName", "a11y-taken-name"), ("OtherEmails", string.Empty), ("CurrentPassword", string.Empty));
        var page = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Matches("<input id=\"profile-principal-name\"[^>]* aria-describedby=\"profile-error profile-principal-name-hint\" aria-invalid=\"true\" autofocus", page);
        Assert.Equal(1, Regex.Count(page, "aria-invalid"));
    }

    [Fact]
    public async Task Too_many_wrong_passwords_on_the_profile_page_focus_the_message_and_mark_no_field()
    {
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings());
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings { MaxLoginAttempts = 2, LockoutMs = 60_000 });
        var user = await _fixture.AddUserAsync("a11y-lockout", Password);
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var account = new Uri("/account", UriKind.Relative);
        var ip = SigninFixture.NewIp();

        async Task<string> SaveAsync(string password)
        {
            using var response = await SigninFixture.PostFormAsync(client, ip, account, await client.GetStringAsync(account, Cancel), "profile-details",
                ("DisplayName", "Someone"), ("PrincipalName", string.Empty), ("OtherEmails", "other@example.test"), ("CurrentPassword", password));
            return await response.Content.ReadAsStringAsync(Cancel);
        }

        var wrong = await SaveAsync("Wrong-guess-1");
        var locked = await SaveAsync("Wrong-guess-2");

        Assert.Matches("<input id=\"profile-current-password\"[^>]* aria-invalid=\"true\" autofocus", wrong);
        Assert.DoesNotContain("tabindex=\"-1\" autofocus", wrong, StringComparison.Ordinal);
        Assert.Contains("Too many wrong passwords.", locked, StringComparison.Ordinal);
        Assert.Matches("role=\"alert\" id=\"profile-error\" tabindex=\"-1\" autofocus", locked);
        Assert.DoesNotContain("aria-invalid", locked, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(locked, " autofocus"));
    }

    [Fact]
    public async Task Too_many_wrong_codes_when_turning_off_two_factor_mark_no_field()
    {
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings());
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings { MaxLoginAttempts = 2, LockoutMs = 60_000 });
        var user = await _fixture.AddUserAsync("a11y-codes", Password);
        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), Totp.NewSecret(), Cancel);
        }

        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var ip = SigninFixture.NewIp();

        async Task<string> TurnOffAsync()
        {
            using var response = await SigninFixture.PostFormAsync(client, ip, SecurityPage, await client.GetStringAsync(SecurityPage, Cancel), "totp-disable", ("DisableCode", "not-a-code"));
            return await response.Content.ReadAsStringAsync(Cancel);
        }

        var wrong = await TurnOffAsync();
        var locked = await TurnOffAsync();

        Assert.Matches("<input id=\"totp-disable-code\"[^>]* aria-describedby=\"security-error\" aria-invalid=\"true\" autofocus", wrong);
        Assert.Contains("Too many attempts.", locked, StringComparison.Ordinal);
        Assert.Matches("role=\"alert\" id=\"security-error\" tabindex=\"-1\" autofocus", locked);
        Assert.DoesNotContain("aria-invalid", locked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_sign_in_is_read_with_the_password_field()
    {
        await UseAsync();
        using var client = _fixture.Factory.AnonymousClient();

        using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), string.Empty, "signin", ("Username", "nobody-here"), ("Password", "Wrong-guess-1"));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Matches("role=\"alert\" id=\"signin-error\"", page);
        Assert.Matches("<input id=\"signin-password\"[^>]* aria-describedby=\"signin-error signin-caps\"[^>]* autofocus", page);
        // The answer doesn't say which of the two was wrong, and neither does the page.
        Assert.DoesNotContain("aria-invalid", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loading_bars_have_a_name_unless_the_page_gives_one()
    {
        Assert.Matches("role=\"progressbar\"[^>]*aria-label=\"Loading\"|aria-label=\"Loading\"[^>]*role=\"progressbar\"", await RenderBarAsync([]));
        var named = await RenderBarAsync(new() { ["aria-label"] = "Working" });
        Assert.Contains("aria-label=\"Working\"", named, StringComparison.Ordinal);
        Assert.DoesNotContain("Loading", named, StringComparison.Ordinal);
    }

    private static async Task<string> RenderBarAsync(Dictionary<string, object?> attributes)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMudServices();
        services.AddScoped<IComponentActivator, MudInputDefaults>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<MudProgressLinear>(ParameterView.FromDictionary(attributes))).ToHtmlString());
    }

    private async Task UseAsync()
    {
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings());
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings());
    }
}
