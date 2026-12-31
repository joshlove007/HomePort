using System.ComponentModel;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Backups;
using HomePort.Web.Mail;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Settings;

/// <summary>Email, security alerts and the backup schedule: Admins only, and with secrets that are set here but never read.</summary>
internal static partial class SettingsApiEndpoints
{
    internal class MailArea : IWithSecrets
    {
        /// <summary>The SMTP server's host name; empty while email isn't set up.</summary>
        public string? Host { get; set; }

        public int Port { get; set; }

        /// <summary><c>starttls</c>, <c>tls</c> or <c>none</c>.</summary>
        public string? Security { get; set; }

        public string? Username { get; set; }

        /// <summary>Whether a password is stored.</summary>
        [ReadOnly(true)]
        public bool PasswordSet { get; set; }

        /// <summary>Instead of a stored password: the file it's read from, <c>file:/run/secrets/name</c>.</summary>
        public string? PasswordFile { get; set; }

        public string? FromAddress { get; set; }

        public string? FromName { get; set; }

        public bool UseCustomCertificate { get; set; }

        /// <summary>Where links in emails point; empty uses HomePort's public address.</summary>
        public string? PortalUrl { get; set; }

        [JsonIgnore]
        public Dictionary<string, DateTime> SecretsSet { get; init; } = [];
    }

    internal sealed class MailChange : MailArea, IConfirmed
    {
        /// <summary>Write-only; empty removes it. Needs <c>secrets:write</c>.</summary>
        public string? Password { get; set; }

        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    internal class AlertsArea : IWithSecrets
    {
        public bool NewAdmin { get; set; }

        public bool FailedSignIns { get; set; }

        public int FailedSignInCount { get; set; }

        public int FailedSignInMinutes { get; set; }

        public bool NewDevice { get; set; }

        public bool ProtectionOff { get; set; }

        public bool ImportRun { get; set; }

        public bool BackupRestore { get; set; }

        public bool AgentPlan { get; set; }

        public bool TrustedChange { get; set; }

        public bool Certificate { get; set; }

        public bool AppPublic { get; set; }

        public bool CredentialDue { get; set; }

        public bool AlertsFromRigging { get; set; }

        public bool AlertsFromShip { get; set; }

        public bool EmailEnabled { get; set; }

        /// <summary>The Admins who get the email.</summary>
        public List<int>? EmailUserIds { get; set; }

        public bool WebhookEnabled { get; set; }

        /// <summary>Where the stored address points. The address itself is a secret.</summary>
        [ReadOnly(true)]
        public string? WebhookHost { get; set; }

        public bool WebhookAllowLan { get; set; }

        [ReadOnly(true)]
        public bool WebhookUrlSet { get; set; }

        [ReadOnly(true)]
        public bool WebhookSecretSet { get; set; }

        public bool NtfyEnabled { get; set; }

        public string? NtfyServer { get; set; }

        public bool NtfyAllowLan { get; set; }

        [ReadOnly(true)]
        public bool NtfyTopicSet { get; set; }

        [ReadOnly(true)]
        public bool NtfyTokenSet { get; set; }

        [JsonIgnore]
        public Dictionary<string, DateTime> SecretsSet { get; init; } = [];
    }

    /// <summary>The four secrets are write-only; an empty one is removed. They need <c>secrets:write</c>.</summary>
    internal sealed class AlertsChange : AlertsArea, IConfirmed
    {
        public string? WebhookUrl { get; set; }

        /// <summary>Signs every request; at least 16 characters.</summary>
        public string? WebhookSecret { get; set; }

        public string? NtfyTopic { get; set; }

        public string? NtfyToken { get; set; }

        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    internal sealed class BackupsArea
    {
        /// <summary><c>off</c>, <c>daily</c> or <c>weekly</c>.</summary>
        public string? Schedule { get; set; }

        /// <summary>How many to keep, newest first; 0 keeps them all.</summary>
        public int KeepLast { get; set; }
    }

    private static async Task<MailArea> ReadMailAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<MailSettings>(MailSettings.Section, cancellationToken);
        var secrets = await SecretsSetAsync(call, [MailSettings.PasswordSecret], cancellationToken);
        return new MailArea
        {
            Host = WithoutLogin(saved.Host),
            Port = saved.Port,
            Security = saved.Security,
            Username = saved.Username,
            PasswordSet = secrets.Count > 0,
            PasswordFile = saved.PasswordFile,
            FromAddress = saved.FromAddress,
            FromName = saved.FromName,
            UseCustomCertificate = saved.UseCustomCertificate,
            PortalUrl = WithoutLogin(saved.PortalUrl),
            SecretsSet = secrets,
        };
    }

    // Only what's different is set, so an address shown without its login isn't saved without it by a change to something else.
    private static async Task<AdminError?> SaveMailAsync(AdminCall call, MailArea before, MailArea next, MailChange body, CancellationToken cancellationToken)
    {
        var mail = await Store(call).GetCheckedAsync<MailSettings>(MailSettings.Section, cancellationToken);
        // The file and the server together would send what's in any file HomePort can read somewhere.
        if (call.IsToken && !string.IsNullOrWhiteSpace(next.PasswordFile) && next.PasswordFile != before.PasswordFile)
        {
            return new AdminError(StatusCodes.Status403Forbidden,
                "Which file the mail password is read from is set by a person, on the Email page. A token can send a password instead.", Code: "auth.not-for-tokens");
        }

        mail.Host = next.Host == before.Host ? mail.Host : next.Host ?? string.Empty;
        mail.PortalUrl = next.PortalUrl == before.PortalUrl ? mail.PortalUrl : next.PortalUrl ?? string.Empty;
        mail.Port = next.Port;
        mail.Security = next.Security ?? string.Empty;
        mail.Username = next.Username ?? string.Empty;
        mail.PasswordFile = next.PasswordFile ?? string.Empty;
        mail.FromAddress = next.FromAddress ?? string.Empty;
        mail.FromName = next.FromName ?? string.Empty;
        mail.UseCustomCertificate = next.UseCustomCertificate;
        return await MailAdmin.SaveAsync(call, mail, body.Password, cancellationToken);
    }

    private static async Task<AlertsArea> ReadAlertsAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, cancellationToken);
        var secrets = await SecretsSetAsync(call,
            [SecurityAlertSettings.WebhookUrlName, SecurityAlertSettings.WebhookSecretName, SecurityAlertSettings.NtfyTopicName, SecurityAlertSettings.NtfyTokenName], cancellationToken);
        return new AlertsArea
        {
            NewAdmin = saved.NewAdmin,
            FailedSignIns = saved.FailedSignIns,
            FailedSignInCount = saved.FailedSignInCount,
            FailedSignInMinutes = saved.FailedSignInMinutes,
            NewDevice = saved.NewDevice,
            ProtectionOff = saved.ProtectionOff,
            ImportRun = saved.ImportRun,
            BackupRestore = saved.BackupRestore,
            AgentPlan = saved.AgentPlan,
            TrustedChange = saved.TrustedChange,
            Certificate = saved.Certificate,
            AppPublic = saved.AppPublic,
            CredentialDue = saved.CredentialDue,
            AlertsFromRigging = saved.AlertsFromRigging,
            AlertsFromShip = saved.AlertsFromShip,
            EmailEnabled = saved.Email.Enabled,
            EmailUserIds = [.. saved.Email.UserIds],
            WebhookEnabled = saved.Webhook.Enabled,
            WebhookHost = saved.Webhook.Host,
            WebhookAllowLan = saved.Webhook.AllowLan,
            WebhookUrlSet = secrets.ContainsKey(SecurityAlertSettings.WebhookUrlName),
            WebhookSecretSet = secrets.ContainsKey(SecurityAlertSettings.WebhookSecretName),
            NtfyEnabled = saved.Ntfy.Enabled,
            NtfyServer = WithoutLogin(saved.Ntfy.Server),
            NtfyAllowLan = saved.Ntfy.AllowLan,
            NtfyTopicSet = secrets.ContainsKey(SecurityAlertSettings.NtfyTopicName),
            NtfyTokenSet = secrets.ContainsKey(SecurityAlertSettings.NtfyTokenName),
            SecretsSet = secrets,
        };
    }

    private static async Task<AdminError?> SaveAlertsAsync(AdminCall call, AlertsArea before, AlertsArea next, AlertsChange body, CancellationToken cancellationToken)
    {
        var (admins, chosen) = (before.EmailUserIds!, next.EmailUserIds ?? []);
        // The page folds a channel that's off away and the save keeps it as it was; a caller of the API is told instead.
        if ((!next.EmailEnabled && !chosen.SequenceEqual(admins) ? Off("emailUserIds", "emailEnabled")
            : next.WebhookEnabled ? null
            : body.WebhookUrl is not null ? Off("webhookUrl", "webhookEnabled")
            : body.WebhookSecret is not null ? Off("webhookSecret", "webhookEnabled")
            : next.WebhookAllowLan != before.WebhookAllowLan ? Off("webhookAllowLan", "webhookEnabled")
            : null) is { } folded)
        {
            return folded;
        }

        if ((next.NtfyEnabled ? null
            : body.NtfyTopic is not null ? Off("ntfyTopic", "ntfyEnabled")
            : body.NtfyToken is not null ? Off("ntfyToken", "ntfyEnabled")
            : next.NtfyServer != before.NtfyServer ? Off("ntfyServer", "ntfyEnabled")
            : next.NtfyAllowLan != before.NtfyAllowLan ? Off("ntfyAllowLan", "ntfyEnabled")
            : null) is { } foldedToo)
        {
            return foldedToo;
        }

        var added = chosen.Except(admins).ToList();
        if (added.Count > 0 && await call.Db.Users.CountAsync(u => added.Contains(u.Id) && u.GroupId == GroupLevels.Admin, cancellationToken) != added.Count)
        {
            return ApiBody.FieldError("emailUserIds", "Each one is the id of an account in the Admin group.");
        }

        var alerts = await Store(call).GetCheckedAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, cancellationToken);
        alerts.NewAdmin = next.NewAdmin;
        alerts.FailedSignIns = next.FailedSignIns;
        alerts.FailedSignInCount = next.FailedSignInCount;
        alerts.FailedSignInMinutes = next.FailedSignInMinutes;
        alerts.NewDevice = next.NewDevice;
        alerts.ProtectionOff = next.ProtectionOff;
        alerts.ImportRun = next.ImportRun;
        alerts.BackupRestore = next.BackupRestore;
        alerts.AgentPlan = next.AgentPlan;
        alerts.TrustedChange = next.TrustedChange;
        alerts.Certificate = next.Certificate;
        alerts.AppPublic = next.AppPublic;
        alerts.CredentialDue = next.CredentialDue;
        alerts.AlertsFromRigging = next.AlertsFromRigging;
        alerts.AlertsFromShip = next.AlertsFromShip;
        alerts.Email.Enabled = next.EmailEnabled;
        alerts.Email.UserIds = chosen;
        alerts.Webhook.Enabled = next.WebhookEnabled;
        alerts.Webhook.AllowLan = next.WebhookAllowLan;
        alerts.Ntfy.Enabled = next.NtfyEnabled;
        alerts.Ntfy.Server = next.NtfyServer == before.NtfyServer ? alerts.Ntfy.Server : next.NtfyServer ?? string.Empty;
        alerts.Ntfy.AllowLan = next.NtfyAllowLan;
        return await SecurityAlertsAdmin.SaveAsync(call, alerts, new SecurityAlertSecrets(body.WebhookUrl, body.WebhookSecret, body.NtfyTopic, body.NtfyToken));

        static AdminError Off(string field, string channel) =>
            ApiBody.FieldError(field, $"A channel that's off keeps what was saved for it. Turn on {channel} to change {field}.");
    }

    private static async Task<BackupsArea> ReadBackupsAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<BackupSettings>(BackupSettings.Section, cancellationToken);
        return new BackupsArea { Schedule = saved.Schedule, KeepLast = saved.KeepLast };
    }

    private static Task<AdminError?> SaveBackupsAsync(AdminCall call, BackupsArea before, BackupsArea next, BackupsArea body, CancellationToken cancellationToken) =>
        BackupsAdmin.SaveSettingsAsync(call, new BackupSettings { Schedule = next.Schedule ?? string.Empty, KeepLast = next.KeepLast }, cancellationToken);

    /// <summary>Which of the secrets are stored, and since when. Never what they are.</summary>
    private static Task<Dictionary<string, DateTime>> SecretsSetAsync(AdminCall call, string[] names, CancellationToken cancellationToken) =>
        call.Db.Secrets.AsNoTracking().Where(secret => names.Contains(secret.Name)).ToDictionaryAsync(secret => secret.Name, secret => secret.Updated, cancellationToken);

    /// <summary>An address without a user name and password in it. HomePort refuses one with them, but an import or a hand edit can leave one.</summary>
    private static string WithoutLogin(string address)
    {
        var (at, slashes) = (address.LastIndexOf('@'), address.IndexOf("//", StringComparison.Ordinal));
        return at < 0 ? address : (slashes >= 0 && slashes < at ? address[..(slashes + 2)] : string.Empty) + address[(at + 1)..];
    }
}
