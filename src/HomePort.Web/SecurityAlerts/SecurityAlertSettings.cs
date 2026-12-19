using HomePort.Data;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// The <c>securityAlerts</c> settings section: which events alert the admins and through which channels. The webhook's
/// signing secret and the ntfy token live in <see cref="SecretStore"/> (<see cref="WebhookSecretName"/>,
/// <see cref="NtfyTokenName"/>), never here.
/// </summary>
internal sealed class SecurityAlertSettings
{
    public const string Section = "securityAlerts";
    public const string WebhookSecretName = "securityAlerts.webhookSecret";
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

    internal sealed class EmailChannel
    {
        public bool Enabled { get; set; }

        /// <summary>Admins who get the email; only accounts still in the Admin group with an address receive it.</summary>
        public IReadOnlyCollection<int> UserIds { get; set; } = [];
    }

    internal sealed class WebhookChannel
    {
        public bool Enabled { get; set; }

        public string Url { get; set; } = string.Empty;

        /// <summary>Private (LAN) addresses are refused unless this is on; loopback, link-local and metadata never work.</summary>
        public bool AllowLan { get; set; }
    }

    internal sealed class NtfyChannel
    {
        public bool Enabled { get; set; }

        public string Server { get; set; } = "https://ntfy.sh";

        public string Topic { get; set; } = string.Empty;

        public bool AllowLan { get; set; }
    }
}
