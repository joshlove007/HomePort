using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Sso.Seerr;

/// <summary>
/// Seerr (or Overseerr) single sign-on (settings section <c>sso.seerr</c>, property names from docs/import.md). The API
/// key and the fallback account's password are the secrets <see cref="ApiKeySecret"/> and <see cref="FallbackPasswordSecret"/>.
/// </summary>
internal sealed class SeerrSsoSettings : ReadableWhenDamaged
{
    public const string Section = "sso.seerr";
    public const string ApiKeySecret = "sso.seerr.apiKey";
    public const string FallbackPasswordSecret = "sso.seerr.fallbackPassword";

    public const string AuthAuto = "auto";
    public const string AuthLocal = "local";
    public const string AuthJellyfin = "jellyfin";

    /// <summary><c>ssoOverseerr</c>: sign people in to Seerr when they sign in to HomePort.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>overseerrURL</c>: where HomePort reaches Seerr.</summary>
    [Decides]
    public string Url { get; set; } = string.Empty;

    /// <summary><c>overseerrAuthType</c>: <c>auto</c> (ask Seerr which media server it uses), <c>local</c> or <c>jellyfin</c>.</summary>
    [Decides]
    public string AuthType { get; set; } = AuthAuto;

    /// <summary><c>overseerrFallbackUser</c>: the Seerr account (email) people get when their own sign-in fails. Empty for none.</summary>
    [Decides]
    public string FallbackUser { get; set; } = string.Empty;

    /// <summary><c>overseerrDisableCertCheck</c>: accept any TLS certificate from <see cref="Url"/> (wins over <see cref="UseCustomCertificate"/>).</summary>
    public bool DisableCertCheck { get; set; }

    /// <summary><c>overseerrUseCustomCertificate</c>: check <see cref="Url"/>'s TLS certificate against the CA uploaded on the homepage settings page instead of the system's roots.</summary>
    public bool UseCustomCertificate { get; set; }

    /// <summary>Optional <c>file:/run/secrets/...</c> to read the API key from instead of storing it.</summary>
    [Decides]
    public string ApiKeyFile { get; set; } = string.Empty;

    /// <summary>Optional <c>file:/run/secrets/...</c> to read the fallback password from instead of storing it.</summary>
    [Decides]
    public string FallbackPasswordFile { get; set; } = string.Empty;

    // As for Jellyfin's.
    protected override void StayStrict(IReadOnlySet<string> missing) =>
        Enabled &= !IsLost(nameof(Url)) && !IsLost(nameof(AuthType)) && !IsLost(nameof(DisableCertCheck)) && !IsLost(nameof(UseCustomCertificate));

    [JsonIgnore]
    public Uri? ApiUrl => SsoUrls.Parse(Url);
}
