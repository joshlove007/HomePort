using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// Jellyfin single sign-on (settings section <c>sso.jellyfin</c>, property names from docs/import.md). The API key is
/// the secret <see cref="ApiKeySecret"/>, or the file <see cref="ApiKeyFile"/> names.
/// </summary>
internal sealed class JellyfinSsoSettings : ReadableWhenDamaged
{
    public const string Section = "sso.jellyfin";
    public const string ApiKeySecret = "sso.jellyfin.apiKey";

    public const string DefaultPluginRepository = "https://raw.githubusercontent.com/joshlove007/jellyfin-plugin-homeport-sso/manifest/manifest.json";

    /// <summary>The manifest's address from before the plugin was renamed from Organizr SSO; read as the new one.</summary>
    public const string FormerPluginRepository = "https://raw.githubusercontent.com/joshlove007/jellyfin-plugin-organizr-sso/manifest/manifest.json";

    /// <summary><c>ssoJellyfin</c>: sign people in to Jellyfin when they sign in to HomePort.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>jellyfinURL</c>: where HomePort reaches Jellyfin's API.</summary>
    [Decides]
    public string Url { get; set; } = string.Empty;

    /// <summary><c>jellyfinSSOURL</c>: the address browsers use, written into the <c>jellyfin_credentials</c> cookie.</summary>
    [Decides]
    public string PublicUrl { get; set; } = string.Empty;

    /// <summary><c>jellyfinOIDCQuickConnect</c>: sign single sign-on users in to Jellyfin and Seerr with Quick Connect.</summary>
    public bool QuickConnectForOidc { get; set; } = true;

    /// <summary><c>jellyfinDisableCertCheck</c>: accept any TLS certificate from <see cref="Url"/> (wins over <see cref="UseCustomCertificate"/>).</summary>
    public bool DisableCertCheck { get; set; }

    /// <summary><c>jellyfinUseCustomCertificate</c>: check <see cref="Url"/>'s TLS certificate against the CA uploaded on the homepage settings page instead of the system's roots.</summary>
    public bool UseCustomCertificate { get; set; }

    /// <summary><c>jellyfinPluginRepository</c>: the manifest the one-click plugin install adds to Jellyfin.</summary>
    [Decides]
    public string PluginRepository { get; set; } = DefaultPluginRepository;

    /// <summary>Optional <c>file:/run/secrets/...</c> to read the API key from instead of storing it.</summary>
    [Decides]
    public string ApiKeyFile { get; set; } = string.Empty;

    /// <summary>The most <see cref="CookieMinutes"/> can be: 30 days.</summary>
    public const int MaxCookieMinutes = 43_200;

    /// <summary>
    /// HomePort's own: how long the script-readable <c>jellyfin_credentials</c> cookie on the parent domain may live, in
    /// minutes; 0 means as long as the HomePort session. Every sibling app's scripts can read that cookie, so a short
    /// lifetime limits how long a Jellyfin token is exposed there. It isn't a Jellyfin session timeout: the plugin only
    /// checks the cookie when a Jellyfin page loads, so an open Jellyfin tab stays signed in, and the session it handed
    /// over is cleaned up at the next page load after the cookie is gone. Behind the built-in gate, the hand-off gives
    /// Jellyfin's host a host-only copy once this one has expired, so a short lifetime costs nothing there.
    /// </summary>
    public int CookieMinutes { get; set; }

    protected override void BeStrict() => (QuickConnectForOidc, CookieMinutes) = (false, 5);

    // People's passwords go there, so it stays off until an Admin has looked where, and how that's checked.
    protected override void StayStrict(IReadOnlySet<string> missing) =>
        Enabled &= !IsLost(nameof(Url)) && !IsLost(nameof(DisableCertCheck)) && !IsLost(nameof(UseCustomCertificate));

    [JsonIgnore]
    public Uri? ApiUrl => SsoUrls.Parse(Url);

    /// <summary>The server address for the cookie: the public URL, else the API URL (docs/spec/auth-and-sso.md §7.2).</summary>
    [JsonIgnore]
    public string? BrowserUrl => (SsoUrls.Parse(PublicUrl) ?? ApiUrl)?.AbsoluteUri.TrimEnd('/');

    [JsonIgnore]
    public string Repository =>
        string.IsNullOrWhiteSpace(PluginRepository) || string.Equals(PluginRepository.Trim(), FormerPluginRepository, StringComparison.OrdinalIgnoreCase)
            ? DefaultPluginRepository
            : PluginRepository.Trim();
}
