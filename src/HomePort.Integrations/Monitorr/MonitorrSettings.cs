namespace HomePort.Integrations.Monitorr;

/// <summary>
/// The Monitorr widget's settings, section <c>homepage.monitorr</c> (names and defaults are the importer's contract in
/// docs/import.md). Monitorr's service list has no authentication, so there is no secret.
/// </summary>
public sealed class MonitorrSettings
{
    public const string Section = "homepage.monitorr";

    public string Url { get; set; } = string.Empty;

    public string Header { get; set; } = "Monitorr";

    public bool HeaderToggle { get; set; } = true;

    /// <summary>Services as small tiles instead of one row each.</summary>
    public bool Compact { get; set; }

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 60_000;

    /// <summary>Where Monitorr is; null when the URL is empty or not a usable http(s) URL. The shared fixed timeout applies.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
