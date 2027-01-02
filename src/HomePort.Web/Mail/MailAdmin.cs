using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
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
    public const string ReenterPassword =
        "Enter the mail password again (or clear it) when you change the server, port or security, or trust the uploaded CA.";
    public const string ReenterPasswordFile =
        "The mail password is read from a file. To send it to another server (or trust the uploaded CA), clear the file " +
        "reference and save, then set it again.";

    private const string HighRefusal =
        "Which server and sender address HomePort's email uses, and where its links point, is High risk: changing it needs a token with admin:high, or a person.";

    public const int TestsPerWindow = 5;
    public static readonly TimeSpan TestWindow = TimeSpan.FromMinutes(10);

    /// <summary>What's wrong with <paramref name="mail"/> and in which field, or null. Trims it first.</summary>
    public static (string Field, string Message)? Problem(MailSettings mail)
    {
        mail.Host = mail.Host.Trim();
        mail.Username = mail.Username.Trim();
        mail.PasswordFile = mail.PasswordFile.Trim();
        mail.FromAddress = mail.FromAddress.Trim();
        mail.FromName = mail.FromName.Trim();
        mail.PortalUrl = mail.PortalUrl.Trim();
        if (mail.Host.Length > 0 && Uri.CheckHostName(mail.Host) == UriHostNameType.Unknown)
        {
            return ("host", "The mail server must be a host name or IP address, like smtp.example.com.");
        }

        if (mail.Port is < 1 or > 65535)
        {
            return ("port", "The port must be between 1 and 65535.");
        }

        if (mail.Security is not (MailSettings.SecurityNone or MailSettings.SecurityStartTls or MailSettings.SecurityTls))
        {
            return ("security", "Choose how to secure the connection.");
        }

        var badSender = mail.FromName.Length > 100 || mail.FromName.Any(char.IsControl);
        if (badSender || mail.Username.Length > 256 || mail.Username.Any(char.IsControl))
        {
            return (badSender ? "fromName" : "username", "The user name or sender name is too long or has characters that can't be used.");
        }

        if (mail.Username.Length > 0 && mail.Security == MailSettings.SecurityNone)
        {
            return ("username", "HomePort doesn't send a mail password over an unencrypted connection. Choose STARTTLS or TLS, or leave the user name empty.");
        }

        if (mail.Host.Length > 0 && !MailAddresses.IsUsable(mail.FromAddress))
        {
            return ("fromAddress", "Enter the address emails come from, like homeport@example.com.");
        }

        return mail.PortalUrl.Length > 0 && MailSettings.ParseBase(mail.PortalUrl) is null
            ? ("portalUrl", "The address for links must be an http(s) address like https://homepage.example.com, without a query.")
            : null;
    }

    /// <summary>Saves the settings and the password (masked = unchanged, empty = removed) as an Admin, for the page and <c>PATCH /settings/mail</c>; run in a transaction.</summary>
    public static async Task<AdminError?> SaveAsync(AdminCall call, MailSettings submitted, string? password, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        if (Problem(submitted) is { } problem)
        {
            return ApiBody.FieldError(problem.Field, problem.Message);
        }

        var store = call.Services.GetRequiredService<SettingsStore>();
        var secrets = call.Services.GetRequiredService<SecretStore>();
        var saved = await store.GetToRepairAsync<MailSettings>(MailSettings.Section, cancellationToken);
        if (secrets.Files.ProblemWithChange(saved.PasswordFile, submitted.PasswordFile) is { } fileProblem)
        {
            return ApiBody.FieldError("passwordFile", fileProblem);
        }

        // The page's empty field while no password is stored: nothing to remove.
        if (password?.Length == 0 && !await secrets.ExistsAsync(MailSettings.PasswordSecret, cancellationToken))
        {
            password = null;
        }

        if (submitted.Host.Length > 0 && MovesCredential(saved, submitted))
        {
            // The stored password, or the file it's read from, would go to another server or with a weaker check.
            if (SecretStore.KeepsStored(password) && await secrets.ExistsAsync(MailSettings.PasswordSecret, cancellationToken))
            {
                return ApiBody.FieldError("password", ReenterPassword);
            }

            if (saved.PasswordFile.Length > 0 && string.Equals(saved.PasswordFile, submitted.PasswordFile, StringComparison.Ordinal))
            {
                return ApiBody.FieldError("passwordFile", ReenterPasswordFile);
            }
        }

        if ((saved.Damaged || Moves(saved, submitted) || !SecretStore.KeepsStored(password)) &&
            (call.HighRisk("Changing the email server, its sender address or where its links point", HighRefusal) ?? await call.ConfirmAsync(ConfirmGroup.Mail, cancellationToken)) is { } refused)
        {
            return refused;
        }

        SettingsRepair.Audit(call.Db, call.Caller, call.Time, MailSettings.Section, saved);
        await store.SaveWholeAsync(MailSettings.Section, submitted, cancellationToken);
        await secrets.ApplyAsync(MailSettings.PasswordSecret, password, cancellationToken);
        var changed = ChangedFields.Between(saved, submitted);
        if (!SecretStore.KeepsStored(password))
        {
            changed.Add(password.Length == 0 ? "password removed" : "password changed");
        }

        var where = MovesCredential(saved, submitted) ? $"; server {Server(saved)} to {Server(submitted)}" : string.Empty;
        if (saved.PasswordFile != submitted.PasswordFile)
        {
            where += Settings.CredentialBindings.FileAuditWords("password", submitted.PasswordFile);
        }

        AdminAudit.Add(call, "mail.update", $"Email settings: {ChangedFields.Words(changed)}{where}");
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static string Server(MailSettings mail) =>
        mail.Host.Trim().Length == 0 ? "none" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{mail.Host.Trim()}:{mail.Port} ({mail.Security})");

    // Password reset links and security alerts go through this server, and a server may drop mail from a sender it doesn't
    // know. Only the sender's name doesn't matter.
    private static bool Moves(MailSettings before, MailSettings after) =>
        MovesCredential(before, after) || before.UseCustomCertificate != after.UseCustomCertificate || before.Username != after.Username ||
        before.PasswordFile != after.PasswordFile || before.PortalUrl.Trim() != after.PortalUrl ||
        !string.Equals(before.FromAddress.Trim(), after.FromAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The credential-binding rule (<see cref="Settings.CredentialBindings"/>) for the mail server: the stored password
    /// only goes to the server, port and kind of connection it was saved for, with at least as strict a certificate
    /// check. Anything else needs it sent again, so changing settings can't make HomePort hand it to another server.
    /// </summary>
    internal static bool MovesCredential(MailSettings before, MailSettings after) =>
        !string.Equals(before.Host.Trim(), after.Host.Trim(), StringComparison.OrdinalIgnoreCase) ||
        before.Port != after.Port ||
        !string.Equals(before.Security, after.Security, StringComparison.Ordinal) ||
        Homepage.CertificateCheck.Weakens((false, before.UseCustomCertificate), (false, after.UseCustomCertificate));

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

        return await SendTestAsAsync(services, current, to, "the email settings page", cancellationToken);
    }

    /// <summary>
    /// The test email itself, for a sender someone already authorized (the page above, or the compat route at the
    /// API key's level): the address check, the sender's limit, the send and its audit entry.
    /// </summary>
    public static async Task<(bool Sent, string Message)> SendTestAsAsync(
        IServiceProvider services, CurrentUser sender, string? to, string from, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        to = to?.Trim();
        if (!MailAddresses.IsUsable(to))
        {
            return (false, "Enter the address to send the test email to.");
        }

        if (!services.GetRequiredService<RequestLimits>().TryHit($"mail-test:{sender.Id}", TestsPerWindow, TestWindow))
        {
            return (false, TooManyTests);
        }

        var mail = new OutgoingMail(to, "HomePort test email",
            $"""
            This is a test email from HomePort, sent by {sender.Username} from {from}.

            If you can read this, HomePort can send password reset and confirmation emails.
            """);
        try
        {
            await services.GetRequiredService<Mailer>().SendAsync(mail, cancellationToken);
            AdminAudit.Add(db, sender, time, "mail.test", $"Test email sent to {MailAddresses.Mask(to)}");
            await db.SaveChangesAsync(cancellationToken);
            return (true, $"Test email sent to {to}. Check that it arrived (and isn't in spam).");
        }
        catch (MailException exception)
        {
            AdminAudit.Add(db, sender, time, "mail.test.failed", $"Test email to {MailAddresses.Mask(to)}: {exception.Message}");
            await db.SaveChangesAsync(cancellationToken);
            return (false, exception.Message);
        }
    }
}
