using HomePort.Web.Mail;

namespace HomePort.Web.SelfService;

/// <summary>The emails password reset and registration send. Plain text, no tracking, links only to HomePort itself.</summary>
internal static class SelfServiceEmails
{
    private const string Ignore = "If you didn't ask for this, you can ignore this email.";

    public static OutgoingMail ResetLink(string to, string username, string link) => new(to, "Reset your HomePort password",
        $"""
        Someone asked to reset the password of the HomePort account "{username}".

        To choose a new password, open this link within {(int)AccountTokens.ResetLifetime.TotalMinutes} minutes. It works once:

        {link}

        {Ignore} Your password stays as it is.
        """);

    /// <summary>The account's password isn't HomePort's to reset (directory or single sign-on).</summary>
    public static OutgoingMail ManagedElsewhere(string to, string username, bool directory, string? resetUrl) => new(to, "About your HomePort password",
        $"""
        Someone asked to reset the password of the HomePort account "{username}".

        {(directory
            ? "This account signs in with your organization's directory password, so HomePort can't reset it."
            : "This account signs in with single sign-on and has no HomePort password to reset.")}
        {(resetUrl is null ? "Ask your HomePort administrator for help." : $"You can reset it here: {resetUrl}")}

        {Ignore}
        """);

    public static OutgoingMail AdminNotByEmail(string to, string username) => new(to, "About your HomePort password",
        $"""
        Someone asked to reset the password of the HomePort account "{username}".

        For safety, Admin and Co-Admin passwords can't be reset by email. Ask another admin to set a new one, or run
        "admin set-password" on the HomePort server.

        {Ignore}
        """);

    public static OutgoingMail PasswordChanged(string to, string username) => new(to, "Your HomePort password was changed",
        $"""
        The password of the HomePort account "{username}" was just changed with a reset link, and every device that
        was signed in to it was signed out.

        If that wasn't you, contact your HomePort administrator right away.
        """);

    public static OutgoingMail OtherEmailsChanged(string to, string username) => new(to, "Your HomePort email addresses were changed",
        $"""
        The other email addresses of the HomePort account "{username}" were just changed. Password reset and security
        emails go to them as well as the primary address.

        If you didn't expect this, contact your HomePort administrator right away.
        """);

    /// <summary>To an Admin's old address. Never says what the new one is.</summary>
    public static OutgoingMail EmailChanged(string to, string username) => new(to, "Your HomePort email address was changed",
        $"""
        The email address of the HomePort account "{username}" was changed.

        If you didn't expect this, contact your HomePort administrator right away.
        """);

    public static OutgoingMail SignInLinked(string to, string username, string provider) => new(to, "A sign-in was linked to your HomePort account",
        $"""
        A {provider} sign-in was just linked to the HomePort account "{username}". It can sign in to the account from now
        on, also after a password change.

        If that wasn't you, sign in to HomePort, unlink it under Account > Security and change your password. If you can't,
        contact your HomePort administrator right away.
        """);

    /// <summary>Someone made new recovery codes (<c>RecoveryCodes</c>).</summary>
    public static OutgoingMail NewRecoveryCodes(string to, string username) => new(to, "New recovery codes for your HomePort account",
        $"""
        New recovery codes were just made for the HomePort account "{username}". The old ones don't work any more.

        If that wasn't you, sign in to HomePort, make new ones under Account > Security and change your password. If you
        can't, contact your HomePort administrator right away.
        """);

    public static OutgoingMail ConfirmRegistration(string to, string username, string link) => new(to, "Confirm your HomePort account",
        $"""
        Someone asked to create the HomePort account "{username}" with this email address.

        To finish, open this link within {(int)AccountTokens.RegisterLifetime.TotalHours} hours:

        {link}

        {Ignore} No account is created.
        """);

    /// <summary>Someone tried to register with an address that already has an account.</summary>
    public static OutgoingMail AlreadyRegistered(string to, string signInLink) => new(to, "About your HomePort account",
        $"""
        Someone tried to create a HomePort account with this email address, but it already has one.

        If it was you, sign in here (or use "Forgot password?" there): {signInLink}

        {Ignore}
        """);
}
