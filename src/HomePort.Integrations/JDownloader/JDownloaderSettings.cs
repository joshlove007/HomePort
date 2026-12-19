using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.JDownloader;

/// <summary>
/// The JDownloader widget's settings, section <c>homepage.jdownloader</c> (names and defaults are the importer's contract
/// in docs/import.md). <see cref="DownloaderSettings.Url"/> is a MyJD-API bridge's address, not JDownloader's; the
/// username and the password (a secret, <see cref="PasswordSecret"/>) are the bridge's own optional login.
/// </summary>
public sealed class JDownloaderSettings : DownloaderSettings
{
    public const string Section = "homepage.jdownloader";

    public const string PasswordSecret = "homepage.jdownloader.password";

    public string Username { get; set; } = string.Empty;
}
