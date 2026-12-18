using HomePort.Integrations.MediaServer;

namespace HomePort.Integrations.Emby;

/// <summary>
/// The Emby homepage widget's settings, section <c>homepage.emby</c> (docs/import.md). The API key is the secret
/// <see cref="ApiKeySecret"/>, never a property here.
/// </summary>
public sealed class EmbySettings : MediaServerWidgetSettings
{
    public const string Section = "homepage.emby";

    public const string ApiKeySecret = "homepage.emby.apiKey";

    public string Url { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }
}
