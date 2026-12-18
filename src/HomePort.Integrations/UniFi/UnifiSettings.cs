using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.UniFi;

/// <summary>
/// The UniFi widget's settings, section <c>homepage.unifi</c> (names and defaults are the importer's contract in
/// docs/import.md). The password is a secret: <see cref="PasswordSecret"/> in <c>SecretStore</c>.
/// </summary>
public sealed partial class UnifiSettings
{
    public const string Section = "homepage.unifi";

    public const string PasswordSecret = "homepage.unifi.password";

    /// <summary>The site UniFi OS consoles always use, and classic controllers when none is set.</summary>
    public const string DefaultSite = "default";

    public string Url { get; set; } = string.Empty;

    /// <summary>A local controller account (case-sensitive; on UniFi OS a local admin without 2FA).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>The site's short name (not its description), classic controllers only.</summary>
    public string SiteName { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; } = true;

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 600_000;

    /// <summary>The site to ask a classic controller about.</summary>
    [JsonIgnore]
    public string Site => string.IsNullOrWhiteSpace(SiteName) ? DefaultSite : SiteName.Trim();

    /// <summary>
    /// Where the controller is and how to connect, or null when the URL isn't usable. Requests get the shared fixed
    /// timeout (<see cref="IntegrationHttp.DefaultTimeout"/>), not one derived from the refresh interval, which can be
    /// anything from a few seconds to many minutes.
    /// </summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);

    /// <summary>Site names are short ids such as <c>default</c> or <c>a1b2c3d4</c>; anything else never goes into a path.</summary>
    public static bool IsValidSite(string? site) => site is not null && SitePattern().IsMatch(site);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex SitePattern();
}
