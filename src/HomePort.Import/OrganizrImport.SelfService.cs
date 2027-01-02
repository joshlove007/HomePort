using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// config.php: Organizr's PHP Mailer plugin and its registration and recovery switches. HomePort keeps them in the
// sections "mail" (HomePort.Web/Mail/MailSettings.cs) and "signin.selfservice" (HomePort.Web/SelfService/
// SelfServiceSettings.cs); the property names and values here must match those classes. Passwords only ever go to the
// secret store.
public sealed partial class OrganizrImport
{
    public const string MailSection = "mail";
    public const string MailPasswordSecret = "mail.password";
    public const string SelfServiceSection = "signin.selfservice";

    private const string MailerPrefix = "PHPMAILER-";
    private const string MailerEnabledKey = MailerPrefix + "enabled";

    /// <summary>
    /// <c>disableRecoverPass</c> turns "Forgot password?" off; <c>registrationPassword</c> (the secret itself is
    /// <see cref="SettingsMap.Secrets"/>' job) without <c>hideRegistration</c> is registration with that password.
    /// Organizr has no registration without one, so anything else is off.
    /// </summary>
    private static void MapSelfService(Run run, Dictionary<string, JsonObject> sections)
    {
        var section = SectionOf(sections, SelfServiceSection);
        section["recoveryEnabled"] = !Flag(run, "disableRecoverPass", false, $"settings {SelfServiceSection}.recoveryEnabled (inverted)");
        var hidden = Flag(run, "hideRegistration", false, $"settings {SelfServiceSection}.registration");
        var hasPassword = !string.IsNullOrEmpty(Loose.Text(run.Config.Values.GetValueOrDefault("registrationPassword")));
        section["registration"] = hasPassword && !hidden ? "password" : "off";
        if (hasPassword && !hidden)
        {
            run.Report.Info("Registration with the registration password is on, as in Organizr. HomePort emails a link to confirm the address before it " +
                            "creates the account, so it stays closed until email is set up; change either at Admin > Recovery & sign-up.");
        }
    }

    /// <summary>
    /// The PHP Mailer plugin's SMTP server, while the plugin is on (otherwise HomePort's email settings are left alone
    /// and the keys stay in the unmapped bag). Its templates aren't used: HomePort writes its own plain-text emails.
    /// </summary>
    private async Task MapMailAsync(Run run, Dictionary<string, JsonObject> sections, CancellationToken cancellationToken)
    {
        if (!run.Config.Has(MailerEnabledKey) || !Flag(run, MailerEnabledKey, false, $"settings {MailSection} (imported only while on)"))
        {
            if (run.Config.Values.Keys.Any(key => key.StartsWith(MailerPrefix, StringComparison.Ordinal) && key != MailerEnabledKey))
            {
                run.Report.Info("Organizr's PHP Mailer plugin was off, so HomePort's email settings were left as they are (its keys are kept in the unmapped bag).");
            }

            return;
        }

        if (run.Unreadable.Contains(MailSection))
        {
            // Its password would be stored right here. The keys stay in the unmapped bag.
            WarnUnreadable(run, MailSection);
            return;
        }

        var mail = SectionOf(sections, MailSection);
        var host = MailerText(run, "smtpHost", "host")?.Trim() ?? string.Empty;

        // PHPMailer's "tls" is STARTTLS and its "ssl" is TLS from the first byte.
        var type = (MailerText(run, "smtpHostType", "security") ?? "tls").Trim().ToLowerInvariant();
        var security = type switch { "tls" => "starttls", "ssl" => "tls", _ => "none" };

        var defaultPort = security switch { "starttls" => 587, "tls" => 465, _ => 25 };
        var portText = MailerText(run, "smtpHostPort", "port");
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            port = defaultPort;
            if (!string.IsNullOrWhiteSpace(portText))
            {
                run.Report.Warn($"{MailerPrefix}smtpHostPort isn't a port number, so HomePort uses {defaultPort.ToString(CultureInfo.InvariantCulture)}.");
            }
        }

        var auth = Flag(run, MailerPrefix + "smtpHostAuth", true, $"settings {MailSection}.username");
        var username = MailerText(run, "smtpHostUsername", "username");
        var passwordKey = MailerPrefix + "smtpHostPassword";
        var password = run.Config.Text(passwordKey);

        // The password HomePort sends is bound to the server it was saved for (MailAdmin.MovesCredential). One the import
        // doesn't replace (read from a file, which wins at runtime, or stored while secrets are skipped) must not follow
        // Organizr's server: then HomePort's mail server stays as saved.
        var saved = await SavedMailServerAsync(cancellationToken);
        var moves = !string.Equals(saved.Host, host, StringComparison.OrdinalIgnoreCase) || saved.Port != port || saved.Security != security;
        var kept = saved.PasswordFile.Length > 0 ? "is read from a file"
            : run.Options.SkipSecrets && await db.Secrets.AnyAsync(s => s.Name == MailPasswordSecret, cancellationToken) ? "wasn't replaced (secrets are skipped)"
            : null;
        if (moves && kept is not null)
        {
            run.Report.Warn($"mail: HomePort keeps its own mail server ({saved.Host}:{saved.Port.ToString(CultureInfo.InvariantCulture)}), because its password {kept} " +
                            $"and would otherwise go to Organizr's ({host}:{port.ToString(CultureInfo.InvariantCulture)}). Change the server and password together at Admin > Email.");
        }
        else
        {
            mail["host"] = host;
            mail["security"] = security;
            mail["port"] = port;
            mail["username"] = auth ? username ?? string.Empty : string.Empty;
            if (!run.Options.SkipSecrets)
            {
                // Organizr's credential replaces HomePort's, so a file reference left from before mustn't win over it.
                mail["passwordFile"] = string.Empty;
            }

            if (auth && !string.IsNullOrEmpty(password))
            {
                run.Report.Mappings.Add(new(passwordKey, $"secret {MailPasswordSecret}"));
                await StoreSecretAsync(run, MailPasswordSecret, Reveal(run, passwordKey, password), cancellationToken);
                if (security == "none")
                {
                    run.Report.Warn("Organizr sent email without encryption. HomePort never sends a password unencrypted, so choose STARTTLS or TLS at Admin > Email.");
                }
            }
            else
            {
                await RemoveSecretAsync(run, MailPasswordSecret, cancellationToken);
            }
        }

        if (run.Config.Has(MailerPrefix + "smtpHostSenderName"))
        {
            mail["fromName"] = MailerText(run, "smtpHostSenderName", "fromName") ?? string.Empty;
        }

        if (run.Config.Has(MailerPrefix + "smtpHostSenderEmail"))
        {
            mail["fromAddress"] = MailerText(run, "smtpHostSenderEmail", "fromAddress") ?? string.Empty;
        }
        else
        {
            run.Report.Warn("Organizr sent email from its placeholder sender address; set a real one at Admin > Email.");
        }

        // Always set, so an address an earlier import brought in doesn't outlive Organizr's.
        var domain = MailerText(run, "domain", "portalUrl")?.Trim();
        mail["portalUrl"] = string.Empty;
        if (Uri.TryCreate(domain, UriKind.Absolute, out var portal) && portal.Scheme is "http" or "https")
        {
            mail["portalUrl"] = domain;
        }
        else if (!string.IsNullOrEmpty(domain))
        {
            run.Report.Warn($"{MailerPrefix}domain isn't an http(s) address, so links in emails use HomePort's public URL.");
        }

        if (!Flag(run, MailerPrefix + "verifyCert", true, $"settings {MailSection} (always checked)"))
        {
            run.Report.Warn("Organizr didn't check the mail server's certificate; HomePort always does. For a home-made certificate, upload its CA on the " +
                            "Homepage settings page and turn on the custom certificate at Admin > Email.");
        }

        if (run.Config.Values.Keys.Any(key => key.StartsWith(MailerPrefix + "emailTemplate", StringComparison.Ordinal)))
        {
            run.Report.Info("Organizr's email templates aren't used: HomePort sends its own plain-text emails (the templates are kept in the unmapped bag).");
        }
    }

    /// <summary>The mail server HomePort has saved now, with MailSettings' defaults for what isn't there.</summary>
    private async Task<(string Host, int Port, string Security, string PasswordFile)> SavedMailServerAsync(CancellationToken cancellationToken)
    {
        var row = await db.Settings.FindAsync([MailSection], cancellationToken);
        var saved = row is null ? [] : ParseObject(row.Json);
        string Text(string property) => (SettingsMap.Scalar(saved[property]) as string ?? string.Empty).Trim();
        return (Text("host"), Loose.Int(SettingsMap.Scalar(saved["port"])) ?? 587, saved.ContainsKey("security") ? Text("security") : "starttls", Text("passwordFile"));
    }

    private static string? MailerText(Run run, string name, string property)
    {
        var key = MailerPrefix + name;
        if (run.Config.Has(key))
        {
            run.Report.Mappings.Add(new(key, $"settings {MailSection}.{property}"));
        }

        return run.Config.Text(key);
    }

    /// <summary>A flag key (taken, and reported as mapped to <paramref name="target"/> when present), or <paramref name="fallback"/>.</summary>
    private static bool Flag(Run run, string key, bool fallback, string target)
    {
        var present = run.Config.Has(key);
        var raw = run.Config.Take(key);
        if (present)
        {
            run.Report.Mappings.Add(new(key, target));
        }

        return ToSetting(new SettingRule(string.Empty, string.Empty, key, ValueKind.Flag, fallback), present ? raw : fallback, run.Report).GetValue<bool>();
    }

    private static JsonObject SectionOf(Dictionary<string, JsonObject> sections, string name)
    {
        if (!sections.TryGetValue(name, out var section))
        {
            sections[name] = section = [];
        }

        return section;
    }
}
