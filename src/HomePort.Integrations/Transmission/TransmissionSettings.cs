using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Transmission;

/// <summary>
/// The Transmission widget's settings, section <c>homepage.transmission</c> (names and defaults are the importer's
/// contract in docs/import.md; Organizr's default for <see cref="DownloaderSettings.DisableCertCheck"/> is on here). The
/// RPC password is a secret, <see cref="PasswordSecret"/>, never stored here.
/// </summary>
public sealed class TransmissionSettings : TorrentClientSettings
{
    public const string Section = "homepage.transmission";

    public const string PasswordSecret = "homepage.transmission.password";

    public TransmissionSettings() => DisableCertCheck = true;

    public string Username { get; set; } = string.Empty;
}
