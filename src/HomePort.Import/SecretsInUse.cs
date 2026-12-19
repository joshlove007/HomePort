using System.Globalization;

namespace HomePort.Import;

/// <summary>
/// The secrets from Organizr that HomePort actually reads: the one list that decides which imported secrets the import
/// report and the admin page call "kept but unused". A key mapped in <see cref="SettingsMap.Secrets"/> is read by the
/// feature it's mapped for, so mapping a key adds it here. The importer (and the config API) keep every other
/// secret-looking key as <c>unmapped.&lt;key&gt;</c> so nothing is lost, and nothing in HomePort reads those.
/// </summary>
public static class SecretsInUse
{
    /// <summary>Per-user secrets (<c>users.&lt;id&gt;.&lt;name&gt;</c>) the importer writes: sign-in reads the TOTP secret, Plex SSO the token.</summary>
    public static readonly IReadOnlyList<string> PerUserNames = ["totpSecret", "plexToken"];

    /// <summary>Secret names HomePort reads that an import can write, besides the per-user ones.</summary>
    public static readonly IReadOnlySet<string> Names = SettingsMap.Secrets.Select(rule => rule.Name).ToHashSet(StringComparer.Ordinal);

    private static readonly string UnmappedPrefix = SettingsMap.UnmappedSecretName(string.Empty);

    public static bool IsRead(string name) => Names.Contains(name) || IsPerUser(name);

    /// <summary>
    /// Whether <paramref name="name"/> is a secret an import (or the config API) keeps from Organizr that HomePort never
    /// reads. Only <c>unmapped.*</c> names qualify, so HomePort's own secrets are never offered for deletion.
    /// </summary>
    public static bool IsKeptButUnused(string name) => name.StartsWith(UnmappedPrefix, StringComparison.Ordinal) && !IsRead(name);

    private static bool IsPerUser(string name)
    {
        var parts = name.Split('.');
        return parts.Length == 3 && parts[0] == "users" && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _) && PerUserNames.Contains(parts[2]);
    }
}
