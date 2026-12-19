using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;

namespace HomePort.Web.Mail;

/// <summary>
/// Sends email with the saved <see cref="MailSettings"/>. Each email is one SMTP conversation of at most
/// <see cref="Timeout"/>. Failures are <see cref="MailException"/>s whose message is safe to show; nothing about the
/// message or the password is ever logged.
/// </summary>
internal sealed partial class Mailer(
    HomePortDb db, SettingsStore settings, SecretStore secrets, HomePortOptions options, CustomCertificateAuthority authority, TimeProvider time, ILogger<Mailer> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public Task<MailSettings> GetSettingsAsync(CancellationToken cancellationToken) =>
        settings.GetAsync<MailSettings>(MailSettings.Section, cancellationToken);

    /// <summary>Where links in emails point, or null when neither the email settings nor <c>HomePort__PublicUrl</c> say.</summary>
    public Uri? LinkBase(MailSettings mail) => mail.LinkBase(options.PublicUrl);

    /// <summary>Email can be sent and links in it built: what password reset and email confirmation need.</summary>
    public async Task<bool> CanSendLinksAsync(CancellationToken cancellationToken)
    {
        var mail = await GetSettingsAsync(cancellationToken);
        return mail.IsConfigured && LinkBase(mail) is not null;
    }

    /// <summary>An absolute link to <paramref name="relative"/> (no leading slash) under <see cref="LinkBase"/>.</summary>
    public static string Link(Uri linkBase, string relative) => new Uri(linkBase, relative).AbsoluteUri;

    /// <summary>Sends <paramref name="mail"/>. Throws <see cref="MailException"/> when it can't.</summary>
    public async Task SendAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        if (!MailAddresses.IsUsable(mail.To))
        {
            throw new MailException(MailFailure.RecipientRefused);
        }

        // The settings and the stored password from one snapshot, so a save in between can't pair the old server with
        // the new password. The snapshot ends before connecting; a file reference (from the same snapshot) is read after.
        var (saved, stored) = await SettingsSnapshot.ReadAsync(db, async () =>
        {
            var current = await GetSettingsAsync(cancellationToken);
            var secret = current.Username.Length > 0 && current.PasswordFile.Trim().Length == 0
                ? await secrets.GetAsync(MailSettings.PasswordSecret, cancellationToken)
                : null;
            return (current, secret);
        }, cancellationToken);
        if (!saved.IsConfigured)
        {
            throw new MailException(MailFailure.NotConfigured);
        }

        string? password = null;
        if (saved.Username.Length > 0)
        {
            password = saved.PasswordFile.Trim() is { Length: > 0 } file
                ? await secrets.ResolveAsync(MailSettings.PasswordSecret, file, cancellationToken)
                : stored;
            if (string.IsNullOrEmpty(password))
            {
                throw new MailException(MailFailure.NoPassword);
            }
        }

        var target = new SmtpTarget(saved.Host.Trim(), saved.Port, saved.Security, saved.Username, password, saved.FromAddress, saved.FromName,
            saved.UseCustomCertificate ? CheckAgainstCustomCa : null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            await SmtpConnection.SendAsync(target, mail, time.GetUtcNow(), timeout.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, MailFailure.Timeout, null);
            throw new MailException(MailFailure.Timeout, null, exception);
        }
        catch (MailException exception)
        {
            LogFailed(logger, exception.Failure, exception.Code);
            throw;
        }
    }

    // The uploaded CA instead of the system's roots; the host name must still match.
    private bool CheckAgainstCustomCa(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate, System.Security.Cryptography.X509Certificates.X509Chain? chain, System.Net.Security.SslPolicyErrors errors) =>
        (errors & (System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch | System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable)) == 0 &&
        authority.Validate(certificate, chain);

    [LoggerMessage(EventId = 1500, Level = LogLevel.Warning, Message = "Sending an email failed: {Failure} (reply code {Code})")]
    private static partial void LogFailed(ILogger logger, MailFailure failure, int? code);
}
