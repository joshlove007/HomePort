using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Plugins.Invites;

namespace HomePort.Web.SelfService;

/// <summary>
/// A link under the sign-in form. <see cref="External"/> ones follow the "open in a new tab" setting. <see cref="ResetsPassword"/>
/// marks "Forgot password?": without one the page says whom to ask.
/// </summary>
internal sealed record SignInLink(string Href, string Text, bool External, bool ResetsPassword = false);

/// <summary>
/// The sign-in page's "Forgot password?", "Forgot username?", "Create account" and "Have an invite code?" links, in that order. Forgot password
/// goes to HomePort's own reset page when password reset by email is available (that page offers the external reset
/// link to directory accounts), else to the external link (<c>loginResetUrl</c>, or the password portal's "Forgot
/// password?" page when that's empty) if there is one. Forgot username shows only when <c>loginForgotUsernameUrl</c>
/// is set. Create account goes to the external link (<c>loginRegisterUrl</c>) when one is set, as it replaces the
/// built-in one, else to HomePort's registration page when registration is open, else to the password portal's
/// "Create account" page if it has one. The invite link shows whenever invites can be used, whether or not there are any,
/// so it says nothing about who was invited. The texts (<c>loginResetText</c>, <c>loginForgotUsernameText</c>,
/// <c>loginRegisterText</c>) label them.
/// </summary>
internal static class SelfServiceLinks
{
    public static async Task<List<SignInLink>> ForSignInAsync(IServiceProvider services, SigninSettings signin, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var docks = await Dock.DockApps.LoadAsync(store, cancellationToken);
        var portal = (await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken)).PasswordPortal;
        var resetText = string.IsNullOrWhiteSpace(signin.ResetText) ? "Forgot password?" : signin.ResetText;
        var usernameText = string.IsNullOrWhiteSpace(signin.ForgotUsernameText) ? "Forgot username?" : signin.ForgotUsernameText;
        var registerText = string.IsNullOrWhiteSpace(signin.RegisterText) ? "Create account" : signin.RegisterText;
        var reset = await PasswordRecovery.IsAvailableAsync(services, cancellationToken) ? new SignInLink("/signin/recover", resetText, false, ResetsPassword: true)
            : (PasswordRecovery.ExternalResetLink(signin) ?? portal.ForgotLink) is { } resetUrl ? new SignInLink(resetUrl, resetText, true, ResetsPassword: true)
            : null;
        var username = SafeLink(signin.ForgotUsernameUrl) is { } usernameUrl ? new SignInLink(usernameUrl, usernameText, true) : null;
        var register = SafeLink(signin.RegisterUrl) is { } registerUrl ? new SignInLink(registerUrl, registerText, true)
            : (await Registration.StateAsync(services, cancellationToken)).Open ? new SignInLink(Registration.RegisterPath, registerText, false)
            : portal.RegisterLink is { } portalRegister ? new SignInLink(portalRegister, registerText, true)
            : null;
        var invite = await InviteRules.IsOfferedAsync(services, cancellationToken) ? new SignInLink(InviteRules.RedeemPath, "Have an invite code?", false) : null;
        return [.. new[] { reset, username, register, invite }.OfType<SignInLink>().Select(link => link with { Href = docks.Outside(link.Href) })];
    }

    private static string? SafeLink(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri.AbsoluteUri : null;
}
