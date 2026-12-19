using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// The <c>securityAlerts</c> settings section: which events alert the admins and through which channels. Everything
/// that could let someone post to or read the admins' channels lives in <see cref="SecretStore"/> instead: the webhook's
/// address (Discord and Slack put a token in it) and signing secret, the ntfy topic (on ntfy.sh, knowing it is
/// reading it) and token. The settings only keep the webhook's host and the ntfy server, to show where alerts go.
/// </summary>
internal sealed class SecurityAlertSettings
{
    public const string Section = "securityAlerts";
    public const string WebhookUrlName = "securityAlerts.webhookUrl";
    public const string WebhookSecretName = "securityAlerts.webhookSecret";
    public const string NtfyTopicName = "securityAlerts.ntfyTopic";
    public const string NtfyTokenName = "securityAlerts.ntfyToken";

    public bool NewAdmin { get; set; } = true;

    public bool FailedSignIns { get; set; } = true;

    /// <summary>Failures for one account (or from one address) within <see cref="FailedSignInMinutes"/> that raise an alert.</summary>
    public int FailedSignInCount { get; set; } = 5;

    public int FailedSignInMinutes { get; set; } = 15;

    public bool NewDevice { get; set; } = true;

    public bool ProtectionOff { get; set; } = true;

    public bool ImportRun { get; set; } = true;

    public EmailChannel Email { get; set; } = new();

    public WebhookChannel Webhook { get; set; } = new();

    public NtfyChannel Ntfy { get; set; } = new();

    public bool AnyChannel => Email.Enabled || Webhook.Enabled || Ntfy.Enabled;

    public bool IsOn(SecurityEvent kind) => kind switch
    {
        SecurityEvent.NewAdmin => NewAdmin,
        SecurityEvent.FailedSignIns => FailedSignIns,
        SecurityEvent.NewDevice => NewDevice,
        SecurityEvent.ProtectionOff => ProtectionOff,
        SecurityEvent.ImportRun => ImportRun,
        _ => true,
    };

    /// <summary>
    /// The saved settings. A webhook address or ntfy topic an older version kept here in plain text moves into the
    /// secret store first (unless one is stored there already) and is cleared from the section.
    /// </summary>
    public static async Task<SecurityAlertSettings> LoadAsync(SettingsStore store, SecretStore secrets, CancellationToken cancellationToken)
    {
        var settings = await store.GetAsync<SecurityAlertSettings>(Section, cancellationToken);
        if (string.IsNullOrEmpty(settings.Webhook.Url) && string.IsNullOrEmpty(settings.Ntfy.Topic))
        {
            return settings;
        }

        if (settings.Webhook.Url is { Length: > 0 } url)
        {
            if (!await secrets.ExistsAsync(WebhookUrlName, cancellationToken))
            {
                await secrets.SetAsync(WebhookUrlName, url.Trim(), cancellationToken);
            }

            settings.Webhook.Host = SecurityAlertNetwork.HostOf(url.Trim());
            settings.Webhook.Url = null;
        }

        if (settings.Ntfy.Topic is { Length: > 0 } topic)
        {
            if (!await secrets.ExistsAsync(NtfyTopicName, cancellationToken))
            {
                await secrets.SetAsync(NtfyTopicName, topic.Trim(), cancellationToken);
            }

            settings.Ntfy.Topic = null;
        }

        await store.SaveAsync(Section, settings, cancellationToken);
        return settings;
    }

    internal sealed class EmailChannel
    {
        public bool Enabled { get; set; }

        /// <summary>Admins who get the email; only accounts still in the Admin group with an address receive it.</summary>
        public IReadOnlyCollection<int> UserIds { get; set; } = [];
    }

    internal sealed class WebhookChannel
    {
        public bool Enabled { get; set; }

        /// <summary>Where the stored address points, for the page and the audit log. The address itself is a secret.</summary>
        public string Host { get; set; } = string.Empty;

        /// <summary>Only read, to move an address an older version saved here into the secret store.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Url { get; set; }

        /// <summary>Private (LAN) addresses are refused unless this is on; loopback, link-local and metadata never work.</summary>
        public bool AllowLan { get; set; }
    }

    internal sealed class NtfyChannel
    {
        public bool Enabled { get; set; }

        public string Server { get; set; } = "https://ntfy.sh";

        /// <summary>Only read, to move a topic an older version saved here into the secret store.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Topic { get; set; }

        public bool AllowLan { get; set; }
    }
}
