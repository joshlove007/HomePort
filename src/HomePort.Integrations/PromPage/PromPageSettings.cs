namespace HomePort.Integrations.PromPage;

/// <summary>
/// The PromPage widget's settings, section <c>homepage.prompage</c> (names and defaults are the importer's contract in
/// docs/import.md). The bearer token is a secret, <see cref="TokenSecret"/>, never stored here.
/// </summary>
public sealed class PromPageSettings
{
    public const string Section = "homepage.prompage";

    public const string TokenSecret = "homepage.prompage.token";

    public string Url { get; set; } = string.Empty;

    public string Header { get; set; } = "Status Page";

    public bool HeaderToggle { get; set; } = true;

    /// <summary>Services as small tiles instead of one row each.</summary>
    public bool Compact { get; set; } = true;

    public bool ShowUptime { get; set; } = true;

    /// <summary>HomePort's own: Organizr has no certificate options for PromPage, so these aren't in the config.</summary>
    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 60_000;

    /// <summary>Where PromPage is; null when the URL is empty or not a usable http(s) URL. The shared fixed timeout applies.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
