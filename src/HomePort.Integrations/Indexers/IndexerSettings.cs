namespace HomePort.Integrations.Indexers;

/// <summary>
/// The Jackett and Prowlarr widgets' settings, sections <c>homepage.jackett</c> and <c>homepage.prowlarr</c> (names
/// and defaults are the importer's contract in docs/import.md). The API key is a secret (<c>homepage.&lt;app&gt;.apiKey</c>),
/// never stored here.
/// </summary>
public sealed class IndexerSettings
{
    public string Url { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    /// <summary>
    /// Organizr's <c>homepage&lt;App&gt;BackholeDownload</c>: whether Admins and Co-Admins may send a search result on
    /// (Jackett saves it in its blackhole folder, Prowlarr hands it to its download client).
    /// </summary>
    public bool BlackholeDownload { get; set; }

    /// <summary>
    /// How often the card reloads (its indexer list, Prowlarr's health), set at the top of the settings page; null is
    /// the widget's default. HomePort's own: Organizr has no refresh setting for these.
    /// </summary>
    public int? RefreshMs { get; set; }

    /// <summary>Where the app is; null when the URL is empty or not a usable http(s) URL.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
