using HomePort.Data;
using HomePort.Web.Compat;
using HomePort.Web.Plugins;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Mail;

/// <summary>
/// Organizr's PHP Mailer routes (docs/spec/api/index.md, "plugin:php-mailer") on HomePort's email settings
/// (<see cref="MailSettings"/>, <c>/admin/email</c>). Admin only, as the email page is: the settings decide who receives
/// password reset links. The settings form never holds the password (<c>***Secure***</c> when one is stored or read from a
/// file); the test email goes to the calling Admin's own address, with the email page's limit. Sending email to users
/// isn't offered (501, see <see cref="OpsCompatEndpoints"/>).
/// </summary>
internal static class MailCompatEndpoints
{
    public static void MapMailCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/plugins/php-mailer/settings", SettingsAsync).RequireCompatGroup(GroupLevels.Admin);
        api.MapGet("/plugins/php-mailer/email/test", TestAsync).RequireCompatGroup(GroupLevels.Admin).RequireSameOrigin();
        api.MapGet("/plugins/php-mailer/email/list", ListAsync).RequireCompatGroup(GroupLevels.Admin);
    }

    private static async Task<IResult> SettingsAsync(SettingsStore store, SecretStore secrets, CancellationToken cancellationToken)
    {
        var mail = await store.GetAsync<MailSettings>(MailSettings.Section, cancellationToken);
        var hasPassword = mail.PasswordFile.Trim().Length > 0 || await secrets.ExistsAsync(MailSettings.PasswordSecret, cancellationToken);
        return PluginCompat.Form(
            PluginCompat.Switch("PHPMAILER-enabled", "Email is set up", mail.IsConfigured),
            PluginCompat.Input("PHPMAILER-smtpHost", "SMTP host", mail.Host),
            PluginCompat.Number("PHPMAILER-smtpHostPort", "SMTP port", mail.Port),
            PluginCompat.Input("PHPMAILER-smtpHostType", "Encryption", mail.Security switch
            {
                MailSettings.SecurityTls => "ssl",
                MailSettings.SecurityNone => "off",
                _ => "tls",
            }),
            PluginCompat.Switch("PHPMAILER-smtpHostAuth", "Sign in to the server", mail.Username.Length > 0),
            PluginCompat.Input("PHPMAILER-smtpHostUsername", "User name", mail.Username),
            PluginCompat.Input("PHPMAILER-smtpHostPassword", "Password", hasPassword ? SecretStore.Masked : string.Empty),
            PluginCompat.Input("PHPMAILER-smtpHostSenderName", "Sender name", mail.FromName),
            PluginCompat.Input("PHPMAILER-smtpHostSenderEmail", "Sender address", mail.FromAddress),
            PluginCompat.Input("PHPMAILER-domain", "Address for links", mail.PortalUrl),
            PluginCompat.Switch("PHPMAILER-verifyCert", "Check the server's certificate", true));
    }

    /// <summary>
    /// At the caller's compat level (the API key counts as Admin even beside a Co-Admin's session), to the signed-in
    /// caller's own address. The API key alone has no address to send to.
    /// </summary>
    private static async Task<IResult> TestAsync(HttpContext http, HomePortDb db)
    {
        var caller = CompatCaller.From(http);
        var to = caller.Id is { } id
            ? await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Email).FirstOrDefaultAsync(http.RequestAborted)
            : null;
        if (!MailAddresses.IsUsable(to))
        {
            return OrganizrResponse.Error("email was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var (sent, message) = await MailAdmin.SendTestAsAsync(http.RequestServices, caller, to, "the PHP Mailer test route", http.RequestAborted);
        return sent
            ? OrganizrResponse.Success(null, message)
            : OrganizrResponse.Error(message, message == MailAdmin.TooManyTests ? StatusCodes.Status429TooManyRequests : message == MailAdmin.CantBeRead ? StatusCodes.Status409Conflict : StatusCodes.Status500InternalServerError);
    }

    /// <summary>Every account with a usable email address, by user name.</summary>
    private static async Task<IResult> ListAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking().Where(u => u.Email != null && u.Email != "")
            .Select(u => new { u.Id, u.Username, u.Email }).ToListAsync(cancellationToken);
        return OrganizrResponse.Success(users.Where(u => MailAddresses.IsUsable(u.Email))
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u => new Dictionary<string, object?> { ["id"] = u.Id, ["username"] = u.Username, ["email"] = u.Email })
            .ToList());
    }
}
