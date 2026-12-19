using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.SelfService;

namespace HomePort.Web.Mail;

/// <summary>
/// The email settings page's changes and its test email, checked on the server. Only Admins: the settings hold the
/// mail password and decide who receives password reset links. Every action re-reads the caller first.
/// </summary>
internal static class MailAdmin
{
    public const string AdminOnly = "Only Admins can change email settings or send a test email.";
    public const string TooManyTests = "That's a lot of test emails. Try again in a few minutes.";

    public const int TestsPerWindow = 5;
    public static readonly TimeSpan TestWindow = TimeSpan.FromMinutes(10);

    /// <summary>What's wrong with <paramref name="mail"/>, or null. Trims it first.</summary>
    public static string? Problem(MailSettings mail)
    {
        mail.Host = mail.Host.Trim();
        mail.Username = mail.Username.Trim();
        mail.PasswordFile = mail.PasswordFile.Trim();
        mail.FromAddress = mail.FromAddress.Trim();
        mail.FromName = mail.FromName.Trim();
        mail.PortalUrl = mail.PortalUrl.Trim();
        if (mail.Host.Length > 0 && Uri.CheckHostName(mail.Host) == UriHostNameType.Unknown)
        {
            return "The mail server must be a host name or IP address, like smtp.example.com.";
        }

        if (mail.Port is < 1 or > 65535)
        {
            return "The port must be between 1 and 65535.";
        }

        if (mail.Security is not (MailSettings.SecurityNone or MailSettings.SecurityStartTls or MailSettings.SecurityTls))
        {
            return "Choose how to secure the connection.";
        }

        if (mail.Username.Length > 256 || mail.Username.Any(char.IsControl) || mail.FromName.Length > 100 || mail.FromName.Any(char.IsControl))
        {
            return "The user name or sender name is too long or has characters that can't be used.";
        }

        if (mail.Username.Length > 0 && mail.Security == MailSettings.SecurityNone)
        {
            return "HomePort doesn't send a mail password over an unencrypted connection. Choose STARTTLS or TLS, or leave the user name empty.";
        }

        if (mail.PasswordFile.Length > 0 && !mail.PasswordFile.StartsWith(SecretStore.FileReferencePrefix, StringComparison.Ordinal))
        {
            return $"A secret file must look like {SecretStore.FileReferencePrefix}/run/secrets/name.";
        }

        if (mail.Host.Length > 0 && !MailAddresses.IsUsable(mail.FromAddress))
        {
            return "Enter the address emails come from, like homeport@example.com.";
        }

        return mail.PortalUrl.Length > 0 && MailSettings.ParseBase(mail.PortalUrl) is null
            ? "The address for links must be an http(s) address like https://homepage.example.com, without a query."
            : null;
    }

    /// <summary>Saves the settings and the password (masked = unchanged, empty = removed) as an Admin; run inside the page's change scope.</summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, MailSettings submitted, string? password)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        if (Problem(submitted) is { } problem)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
        }

        await services.GetRequiredService<SettingsStore>().SaveAsync(MailSettings.Section, submitted);
        await services.GetRequiredService<SecretStore>().ApplyAsync(MailSettings.PasswordSecret, password);
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "mail.update",
            SecretStore.KeepsStored(password) ? "Email settings saved" : "Email settings saved; password changed");
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>Sends a test email with the saved settings to <paramref name="to"/>. Returns whether it worked and what to show.</summary>
    public static async Task<(bool Sent, string Message)> SendTestAsync(IServiceScopeFactory scopes, CurrentUser caller, string? to, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var current = await AdminPage.ResolveCallerAsync(db, caller, time.GetUtcNow().UtcDateTime, cancellationToken);
        if (current is null || current.GroupId != GroupLevels.Admin)
        {
            return (false, AdminOnly);
        }

        to = to?.Trim();
        if (!MailAddresses.IsUsable(to))
        {
            return (false, "Enter the address to send the test email to.");
        }

        if (!services.GetRequiredService<RequestLimits>().TryHit($"mail-test:{current.Id}", TestsPerWindow, TestWindow))
        {
            return (false, TooManyTests);
        }

        var mail = new OutgoingMail(to, "HomePort test email",
            $"""
            This is a test email from HomePort, sent by {current.Username} from the email settings page.

            If you can read this, HomePort can send password reset and confirmation emails.
            """);
        try
        {
            await services.GetRequiredService<Mailer>().SendAsync(mail, cancellationToken);
            AdminAudit.Add(db, current, time, "mail.test", $"Test email sent to {MailAddresses.Mask(to)}");
            await db.SaveChangesAsync(cancellationToken);
            return (true, $"Test email sent to {to}. Check that it arrived (and isn't in spam).");
        }
        catch (MailException exception)
        {
            AdminAudit.Add(db, current, time, "mail.test.failed", $"Test email to {MailAddresses.Mask(to)}: {exception.Message}");
            await db.SaveChangesAsync(cancellationToken);
            return (false, exception.Message);
        }
    }
}
