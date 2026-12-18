namespace HomePort.Integrations.UptimeKuma;

/// <summary>
/// The Uptime Kuma widget's settings, section <c>homepage.uptimekuma</c> (names and defaults are the importer's
/// contract in docs/import.md). The metrics API key is a secret, <see cref="ApiKeySecret"/>, never stored here.
/// </summary>
public sealed class UptimeKumaSettings
{
    public const string Section = "homepage.uptimekuma";

    public const string ApiKeySecret = "homepage.uptimekuma.apiKey";

    public string Url { get; set; } = string.Empty;

    public string Header { get; set; } = "Uptime Kuma";

    public bool HeaderToggle { get; set; } = true;

    /// <summary>Monitors as small tiles instead of one row each.</summary>
    public bool Compact { get; set; } = true;

    public bool ShowLatency { get; set; } = true;

    /// <summary>HomePort's own: Organizr has no certificate options for Uptime Kuma, so these aren't in the config.</summary>
    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 60_000;

    /// <summary>Where Uptime Kuma is; null when the URL is empty or not a usable http(s) URL. The shared fixed timeout applies.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
