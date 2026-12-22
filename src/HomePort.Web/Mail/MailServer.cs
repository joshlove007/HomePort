namespace HomePort.Web.Mail;

/// <summary>
/// The saved email settings and the password they sign in with, read together (<see cref="Mailer.ReadServerAsync"/>).
/// A class rather than a record so no generated <c>ToString</c> ever prints the password.
/// </summary>
internal sealed class MailServer(MailSettings settings, string? password)
{
    public MailSettings Settings { get; } = settings;

    public string? Password { get; } = password;

    /// <summary>Why email can't be sent with these, or null: not set up, or a user name without a readable password.</summary>
    public MailFailure? Problem =>
        !Settings.IsConfigured ? MailFailure.NotConfigured
        : Settings.Username.Length > 0 && string.IsNullOrEmpty(Password) ? MailFailure.NoPassword
        : null;
}
