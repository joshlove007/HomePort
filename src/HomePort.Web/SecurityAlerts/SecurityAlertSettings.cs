using System.Text.Json;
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

    /// <summary>A backup restore staged, and the restore applied at the next start.</summary>
    public bool BackupRestore { get; set; } = true;

    /// <summary>An API token (an AI agent, a service like Rigging) made a plan that waits for an Admin.</summary>
    public bool AgentPlan { get; set; } = true;

    /// <summary>A trusted token changed its own items without approval (ApiTokens.ApiTokenTrust).</summary>
    public bool TrustedChange { get; set; } = true;

    /// <summary>One of HomePort's certificates was renewed. One for a new id or other names is always reported.</summary>
    public bool Certificate { get; set; } = true;

    /// <summary>An app was made public (No sign-in, sign-in on some paths only) or a path rule made one of its paths public.</summary>
    public bool AppPublic { get; set; } = true;

    /// <summary>An API token is about to expire, or a stored key or password hasn't changed in a year (Health.CredentialReminders).</summary>
    public bool CredentialDue { get; set; } = true;

    /// <summary>Alerts Rigging sends to the Logbook. Its critical events are sent whatever this says.</summary>
    public bool AlertsFromRigging { get; set; } = true;

    /// <summary>Alerts SHIP sends to the Logbook, likewise.</summary>
    public bool AlertsFromShip { get; set; } = true;

    public EmailChannel Email { get; set; } = new();

    public WebhookChannel Webhook { get; set; } = new();

    public NtfyChannel Ntfy { get; set; } = new();

    /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    public bool AnyChannel => Email.Enabled || Webhook.Enabled || Ntfy.Enabled;

    public bool IsOn(SecurityEvent kind) => kind switch
    {
        SecurityEvent.NewAdmin => NewAdmin,
        SecurityEvent.FailedSignIns => FailedSignIns,
        SecurityEvent.NewDevice => NewDevice,
        SecurityEvent.ProtectionOff => ProtectionOff,
        SecurityEvent.ImportRun => ImportRun,
        SecurityEvent.BackupRestore => BackupRestore,
        SecurityEvent.AgentPlan => AgentPlan,
        SecurityEvent.AppPublic => AppPublic,
        SecurityEvent.CredentialDue => CredentialDue,
        SecurityEvent.RiggingAlert => AlertsFromRigging,
        SecurityEvent.ShipAlert => AlertsFromShip,
        SecurityEvent.TrustedChange => TrustedChange,
        SecurityEvent.Certificate => Certificate,
        _ => true,
    };

    /// <summary>The saved settings (the channel secrets are read from <see cref="SecretStore"/> separately).</summary>
    public static Task<SecurityAlertSettings> LoadAsync(SettingsStore store, CancellationToken cancellationToken) =>
        store.GetAsync<SecurityAlertSettings>(Section, cancellationToken);

    internal sealed class EmailChannel
    {
        public bool Enabled { get; set; }

        /// <summary>Admins who get the email; only accounts still in the Admin group with an address receive it.</summary>
        public IReadOnlyCollection<int> UserIds { get; set; } = [];

        /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Other { get; set; }
    }

    internal sealed class WebhookChannel
    {
        public bool Enabled { get; set; }

        /// <summary>Where the stored address points, for the page and the audit log. The address itself is a secret.</summary>
        public string Host { get; set; } = string.Empty;

        /// <summary>Private (LAN) addresses are refused unless this is on; loopback, link-local and metadata never work.</summary>
        public bool AllowLan { get; set; }

        /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Other { get; set; }
    }

    internal sealed class NtfyChannel
    {
        public bool Enabled { get; set; }

        public string Server { get; set; } = "https://ntfy.sh";

        public bool AllowLan { get; set; }

        /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Other { get; set; }
    }
}
