namespace HomePort.Integrations.AdGuard;

/// <summary>
/// The AdGuard Home widget's settings, section <c>homepage.adguard</c> (names and defaults are the importer's contract
/// in docs/import.md). The password is a secret, <see cref="PasswordSecret"/>, never stored here.
/// </summary>
public sealed class AdGuardSettings
{
    public const string Section = "homepage.adguard";

    public const string PasswordSecret = "homepage.adguard.password";

    public string Url { get; set; } = string.Empty;

    /// <summary>An AdGuard Home user; empty when it has none (then no sign-in is sent).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Organizr's <c>homepageAdGuardCombine</c>, kept as imported; HomePort's card doesn't use it.</summary>
    public bool Combine { get; set; }

    public bool QueriesToggle { get; set; } = true;

    public bool QueriesBlockedToggle { get; set; } = true;

    public bool PercentToggle { get; set; } = true;

    public bool ProcessingToggle { get; set; } = true;

    public bool DomainListToggle { get; set; }

    public bool HeaderToggle { get; set; } = true;

    /// <summary>HomePort only (Organizr has no such key for AdGuard Home).</summary>
    public bool DisableCertCheck { get; set; }

    /// <summary>HomePort only (Organizr has no such key for AdGuard Home).</summary>
    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 10_000;

    /// <summary>Where AdGuard Home is and how to reach it; null when the URL is empty or not a usable http(s) URL.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
