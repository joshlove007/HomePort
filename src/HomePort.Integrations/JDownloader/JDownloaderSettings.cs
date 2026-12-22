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

    /// <summary>The address the bridge is asked (and the credentials go to), or null when the URL isn't usable.</summary>
    public Uri? Endpoint() => EndpointFor(Url);

    /// <summary>
    /// The bridge's full address: the URL as typed, path and trailing slash kept (<c>http://feedcrawler:9090/api/myjd</c>
    /// isn't asked as <c>.../api/myjd/</c>). Null when it isn't a usable base URL (no query either).
    /// </summary>
    public static Uri? EndpointFor(string? url) => IntegrationServer.TryNormalize(url, out _) ? ParseEndpoint(url) : null;

    public override string CredentialTarget() => Endpoint()?.AbsoluteUri ?? (Url ?? string.Empty).Trim();
}
