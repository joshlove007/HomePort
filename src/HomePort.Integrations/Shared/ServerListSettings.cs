namespace HomePort.Integrations;

/// <summary>
/// The settings of an app that Organizr lets list several servers, comma separated, each with the API key in the same
/// position of the stored key list: CouchPotato (<c>homepage.couchpotato</c>) and SickRage / SickChill
/// (<c>homepage.sickrage</c>). Names and defaults are the importer's contract in docs/import.md. The key list is a
/// secret, <c>homepage.&lt;app&gt;.token</c>, never stored here.
/// </summary>
public sealed class ServerListSettings
{
    public string Url { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    /// <summary>The upcoming card's refresh interval (HomePort's own; Organizr showed these apps in its calendar).</summary>
    public int RefreshMs { get; set; } = 60_000;
}
