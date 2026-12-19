namespace HomePort.Integrations.OctoPrint;

/// <summary>
/// The OctoPrint widget's settings, section <c>homepage.octoprint</c> (names and defaults are the importer's contract in
/// docs/import.md). The API key is a secret, <see cref="ApiKeySecret"/>, never stored here.
/// </summary>
public sealed class OctoPrintSettings
{
    public const string Section = "homepage.octoprint";

    public const string ApiKeySecret = "homepage.octoprint.apiKey";

    public string Url { get; set; } = string.Empty;

    public string Header { get; set; } = "Octoprint";

    public bool HeaderToggle { get; set; } = true;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 10_000;

    /// <summary>Where OctoPrint is; null when the URL is empty or not a usable http(s) URL.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
