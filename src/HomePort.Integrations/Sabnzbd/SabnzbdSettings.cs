using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Sabnzbd;

/// <summary>
/// The SABnzbd widget's settings, section <c>homepage.sabnzbd</c> (names and defaults are the importer's contract in
/// docs/import.md). The API key is a secret, <see cref="ApiKeySecret"/>, never stored here.
/// </summary>
public sealed class SabnzbdSettings : DownloaderSettings
{
    public const string Section = "homepage.sabnzbd";

    public const string ApiKeySecret = "homepage.sabnzbd.apiKey";

    /// <summary>Organizr's API pass-through (<c>/api/v2/socks/sabnzbd/...</c>). Kept for later; HomePort has no pass-through yet.</summary>
    public bool SocksEnabled { get; set; }

    public int SocksGroupId { get; set; } = 999;

    /// <summary>
    /// Organizr allows a comma-separated list of SABnzbd URLs (and one API key per URL); HomePort shows the first, which
    /// is what this and <see cref="FirstEntry"/> pick.
    /// </summary>
    public override IntegrationServer? Server() => IntegrationServer.Create(FirstEntry(Url), DisableCertCheck, UseCustomCertificate);

    /// <summary>The first entry of a comma-separated list, trimmed.</summary>
    public static string FirstEntry(string? list) => (list ?? string.Empty).Split(',', 2)[0].Trim();
}
