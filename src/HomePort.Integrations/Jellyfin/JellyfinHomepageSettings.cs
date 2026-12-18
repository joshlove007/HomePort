using HomePort.Integrations.MediaServer;

namespace HomePort.Integrations.Jellyfin;

/// <summary>
/// The Jellyfin homepage widget's settings, section <c>homepage.jellyfin</c> (docs/import.md). Organizr has one
/// <c>jellyfinURL</c> and one <c>jellyfinToken</c> for single sign-on and the homepage, so the server's address,
/// certificate options and API key are the single sign-on ones (<c>sso.jellyfin</c>), never copies here.
/// </summary>
public sealed class JellyfinHomepageSettings : MediaServerWidgetSettings
{
    public const string Section = "homepage.jellyfin";
}
