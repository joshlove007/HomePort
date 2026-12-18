using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Nzbget;

/// <summary>
/// The NZBGet widget's settings, section <c>homepage.nzbget</c> (names and defaults are the importer's contract in
/// docs/import.md; Organizr's default for <see cref="DownloaderSettings.UseCustomCertificate"/> is on here). The
/// password is a secret, <see cref="PasswordSecret"/>, never stored here.
/// </summary>
public sealed class NzbgetSettings : DownloaderSettings
{
    public const string Section = "homepage.nzbget";

    public const string PasswordSecret = "homepage.nzbget.password";

    public NzbgetSettings() => UseCustomCertificate = true;

    public string Username { get; set; } = string.Empty;

    /// <summary>Organizr's API pass-through (<c>/api/v2/socks/nzbget/...</c>). Kept for later; HomePort has no pass-through yet.</summary>
    public bool SocksEnabled { get; set; }

    public int SocksGroupId { get; set; } = 999;
}
