namespace HomePort.Web.Mail;

/// <summary>
/// One provider's mail server for the Email page, from the provider's own help page (<paramref name="Help"/>, checked
/// 2026-12-31). Choosing one only fills in the form.
/// </summary>
/// <param name="Note">What to sign in with, and what has to be on there first.</param>
internal sealed record MailPreset(string Name, string Host, int Port, string Security, string Note, string Help)
{
    /// <summary>Fills in the server, and nothing about the account or the sender.</summary>
    public void Fill(MailSettings settings)
    {
        (settings.Host, settings.Port, settings.Security) = (Host, Port, Security);
        // These all have a certificate every system trusts.
        settings.UseCustomCertificate = false;
    }
}

internal static class MailPresets
{
    public static readonly IReadOnlyList<MailPreset> All =
    [
        new("Gmail", "smtp.gmail.com", 465, MailSettings.SecurityTls,
            "Sign in with your full Gmail address and an app password, not your Google password. Google only gives app passwords to accounts with 2-Step Verification on, " +
            "and not with Advanced Protection, with security keys as the only second step, or on some work and school accounts.",
            "https://support.google.com/accounts/answer/185833"),
        new("Microsoft 365", "smtp.office365.com", 587, MailSettings.SecurityStartTls,
            "Sign in with the mailbox's address and password. That's basic sign-in, the only kind HomePort can use here, and Microsoft is phasing it out: it only works while Authenticated SMTP is on for the mailbox, " +
            "and never with security defaults on. At the end of January 2027 Microsoft switches it off for everyone until an admin allows it again, and organizations made after that start without it. " +
            "If you're setting up something new, choose another provider.",
            "https://learn.microsoft.com/exchange/clients-and-mobile-in-exchange-online/authenticated-client-smtp-submission"),
        new("Fastmail", "smtp.fastmail.com", 465, MailSettings.SecurityTls,
            "Sign in with your full Fastmail address and an app password; your normal password doesn't work. Basic plans can't send this way.",
            "https://www.fastmail.com/help/articles/1500000278342"),
        new("iCloud Mail", "smtp.mail.me.com", 587, MailSettings.SecurityStartTls,
            "Sign in with your full iCloud Mail address, like name@icloud.com, and an app-specific password, not your Apple Account password.",
            "https://support.apple.com/102525"),
    ];

    /// <summary>The provider whose server <paramref name="host"/> is, or null.</summary>
    public static MailPreset? For(string? host) => All.FirstOrDefault(preset => preset.Host.Equals(host?.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
}
