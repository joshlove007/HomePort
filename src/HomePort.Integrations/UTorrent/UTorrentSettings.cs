using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.UTorrent;

/// <summary>
/// The uTorrent widget's settings, section <c>homepage.utorrent</c> (names and defaults are the importer's contract in
/// docs/import.md). The WebUI password is a secret, <see cref="PasswordSecret"/>, never stored here. Organizr's cached
/// token and cookie (<c>uTorrentToken</c>, <c>uTorrentCookie</c>) aren't settings here: HomePort keeps them in memory.
/// </summary>
public sealed class UTorrentSettings : TorrentClientSettings
{
    public const string Section = "homepage.utorrent";

    public const string PasswordSecret = "homepage.utorrent.password";

    public string Username { get; set; } = string.Empty;
}
