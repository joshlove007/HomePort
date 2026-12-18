using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Deluge;

/// <summary>
/// The Deluge widget's settings, section <c>homepage.deluge</c> (names and defaults are the importer's contract in
/// docs/import.md). The web UI password is a secret, <see cref="PasswordSecret"/>, never stored here.
/// </summary>
public sealed class DelugeSettings : TorrentClientSettings
{
    public const string Section = "homepage.deluge";

    public const string PasswordSecret = "homepage.deluge.password";

    /// <summary>Leave each torrent's state out of the card.</summary>
    public bool HideStatus { get; set; } = true;
}
