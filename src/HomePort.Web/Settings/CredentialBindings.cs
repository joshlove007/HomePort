using System.Text.Json.Nodes;
using HomePort.Import;
using HomePort.Integrations;

namespace HomePort.Web.Settings;

/// <summary>
/// The rule the qBittorrent and UniFi settings pages enforce, for every app whose stored credential HomePort sends to
/// a configured URL: a stored secret is only kept while the URL stays the same and the certificate check isn't
/// loosened. Otherwise whoever makes the change must send the secret again (or clear it), so changing settings can
/// never send a stored credential somewhere new.
/// </summary>
internal static class CredentialBindings
{
    /// <summary>
    /// A section whose <c>url</c> its <see cref="Secrets"/> are sent to. <see cref="Files"/> are the section's own
    /// properties that point the same credentials at a file (<c>file:/run/secrets/...</c>), which win at runtime.
    /// </summary>
    internal sealed record Binding(string Section, string[] Secrets, string[] Files);

    public static IReadOnlyList<Binding> All { get; } =
    [
        new("homepage.qbittorrent", ["homepage.qbittorrent.password"], []),
        new("homepage.unifi", ["homepage.unifi.password"], []),
        new("homepage.plex", ["homepage.plex.token"], []),
        new("sso.jellyfin", ["sso.jellyfin.apiKey"], ["apiKeyFile"]),
        new("sso.seerr", ["sso.seerr.apiKey", "sso.seerr.fallbackPassword"], ["apiKeyFile", "fallbackPasswordFile"]),
    ];

    public static string Message(string key) =>
        $"Send {key} again: with these changes it would go to another address or with a weaker certificate check.";

    /// <summary>A file reference can't be re-sent or cleared through the config, so the change has to be made on the admin page.</summary>
    public static string FileMessage(string section, string property) =>
        $"{section}.{property} reads a credential from a file, which would then go to another address or with a weaker " +
        "certificate check. Change the URL and certificate options on the admin page instead.";

    /// <summary>
    /// Whether moving <paramref name="binding"/>'s settings from <paramref name="before"/> to <paramref name="after"/>
    /// (property name to the value as the config reads it) needs its secrets sent again. Clearing the URL doesn't.
    /// </summary>
    public static bool NeedsSecretsAgain(Func<string, JsonNode?> before, Func<string, JsonNode?> after)
    {
        var url = Text(after("url"));
        return url.Trim().Length > 0 && (
            !SameUrl(Text(before("url")), url) ||
            Loosened(before("disableCertCheck"), after("disableCertCheck")) ||
            Loosened(before("useCustomCertificate"), after("useCustomCertificate")));
    }

    /// <summary>The config key a secret is sent and read as.</summary>
    public static string KeyOf(string secretName) => Array.Find(SettingsMap.Secrets, rule => rule.Name == secretName)?.Key ?? secretName;

    private static bool Loosened(JsonNode? before, JsonNode? after) => SettingsMap.Scalar(after) is true && SettingsMap.Scalar(before) is not true;

    private static bool SameUrl(string before, string after) =>
        IntegrationServer.TryNormalize(before, out var old) && IntegrationServer.TryNormalize(after, out var next)
            ? string.Equals(old.AbsoluteUri, next.AbsoluteUri, StringComparison.Ordinal)
            : string.Equals(before.Trim(), after.Trim(), StringComparison.Ordinal);

    private static string Text(JsonNode? value) => SettingsMap.Scalar(value) as string ?? string.Empty;
}
