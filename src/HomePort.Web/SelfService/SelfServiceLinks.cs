using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.SelfService;

/// <summary>A link under the sign-in form. <see cref="External"/> ones follow the "open in a new tab" setting.</summary>
internal sealed record SignInLink(string Href, string Text, bool External);

/// <summary>
/// The sign-in page's "Forgot password?" and "Create account" links. Forgot password goes to HomePort's own reset page
/// when password reset by email is available (that page offers the external reset link to directory accounts), else to
/// the external link (<c>loginResetUrl</c>, or the password portal's "Forgot password?" page when that's empty) if
/// there is one. Create account goes to the external link (<c>loginRegisterUrl</c>) when one is set, as it replaces
/// the built-in one, else to HomePort's registration page when registration is open, else to the password portal's
/// "Create account" page if it has one. The texts (<c>loginResetText</c>, <c>loginRegisterText</c>) label either.
/// </summary>
internal static class SelfServiceLinks
{
    public static async Task<(SignInLink? Reset, SignInLink? Register)> ForSignInAsync(IServiceProvider services, SigninSettings signin, CancellationToken cancellationToken)
    {
        var portal = (await services.GetRequiredService<SettingsStore>().GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken)).PasswordPortal;
        var resetText = string.IsNullOrWhiteSpace(signin.ResetText) ? "Forgot password?" : signin.ResetText;
        var registerText = string.IsNullOrWhiteSpace(signin.RegisterText) ? "Create account" : signin.RegisterText;
        var reset = await PasswordRecovery.IsAvailableAsync(services, cancellationToken) ? new SignInLink("/signin/recover", resetText, false)
            : (PasswordRecovery.ExternalResetLink(signin) ?? portal.ForgotLink) is { } resetUrl ? new SignInLink(resetUrl, resetText, true)
            : null;
        var register = SafeLink(signin.RegisterUrl) is { } registerUrl ? new SignInLink(registerUrl, registerText, true)
            : (await Registration.StateAsync(services, cancellationToken)).Open ? new SignInLink(Registration.RegisterPath, registerText, false)
            : portal.RegisterLink is { } portalRegister ? new SignInLink(portalRegister, registerText, true)
            : null;
        return (reset, register);
    }

    private static string? SafeLink(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri.AbsoluteUri : null;
}
