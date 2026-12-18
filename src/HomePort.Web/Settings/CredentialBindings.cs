using System.Text.Json.Nodes;
using HomePort.Import;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.HealthChecks;
using HomePort.Web.Sso;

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
    /// <see cref="Address"/> is where its client actually sends for a configured URL, as comparable text (null when unusable).
    /// </summary>
    internal sealed record Binding(string Section, string[] Secrets, string[] Files, Func<string, string?> Address);

    public static IReadOnlyList<Binding> All { get; } =
    [
        new("homepage.qbittorrent", ["homepage.qbittorrent.password"], [], IntegrationAddress),
        new("homepage.unifi", ["homepage.unifi.password"], [], IntegrationAddress),
        new("homepage.plex", ["homepage.plex.token"], [], IntegrationAddress),
        new("homepage.ombi", ["homepage.ombi.apiKey"], [], IntegrationAddress),
        new("homepage.emby", ["homepage.emby.apiKey"], [], IntegrationAddress),
        new("homepage.sonarr", ["homepage.sonarr.token"], [], ArrAddresses),
        new("homepage.radarr", ["homepage.radarr.token"], [], ArrAddresses),
        new("homepage.lidarr", ["homepage.lidarr.token"], [], ArrAddresses),
        new("homepage.sabnzbd", ["homepage.sabnzbd.apiKey"], [], SabnzbdAddress),
        new("homepage.nzbget", ["homepage.nzbget.password"], [], IntegrationAddress),
        new("homepage.transmission", ["homepage.transmission.password"], [], IntegrationAddress),
        new("homepage.deluge", ["homepage.deluge.password"], [], IntegrationAddress),
        new("homepage.tautulli", ["homepage.tautulli.apiKey"], [], TautulliAddress),
        new("homepage.uptimekuma", ["homepage.uptimekuma.apiKey"], [], IntegrationAddress),
        // A comma-separated list of URLs, one key each: compared entry by entry (SameAddressList).
        new("homepage.healthchecks", ["homepage.healthchecks.apiKey"], [], IntegrationAddress),
        // A Pi-hole URL list only counts as unchanged when it's exactly the same text.
        new("homepage.pihole", ["homepage.pihole.token"], [], url => url.Contains(',', StringComparison.Ordinal) ? null : IntegrationAddress(url)),
        new("homepage.adguard", ["homepage.adguard.password"], [], IntegrationAddress),
        new("sso.jellyfin", ["sso.jellyfin.apiKey"], ["apiKeyFile"], SsoAddress),
        new("sso.seerr", ["sso.seerr.apiKey", "sso.seerr.fallbackPassword"], ["apiKeyFile", "fallbackPasswordFile"], SsoAddress),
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
    public static bool NeedsSecretsAgain(Binding binding, Func<string, JsonNode?> before, Func<string, JsonNode?> after)
    {
        var url = Text(after("url"));
        return url.Trim().Length > 0 && (
            !SameAddress(binding, Text(before("url")), url) ||
            Homepage.CertificateCheck.Weakens(
                (IsOn(before("disableCertCheck")), IsOn(before("useCustomCertificate"))),
                (IsOn(after("disableCertCheck")), IsOn(after("useCustomCertificate")))));
    }

    /// <summary>The config key a secret is sent and read as.</summary>
    public static string KeyOf(string secretName) => Array.Find(SettingsMap.Secrets, rule => rule.Name == secretName)?.Key ?? secretName;

    private static bool IsOn(JsonNode? value) => SettingsMap.Scalar(value) is true;

    /// <summary>Whether both URLs reach the same address the way the binding's client reads them; unusable ones must match exactly.</summary>
    private static bool SameAddress(Binding binding, string before, string after) =>
        binding.Section == HealthChecksSettings.Section ? SameAddressList(before, after)
        : binding.Address(before) is { } old && binding.Address(after) is { } next
            ? string.Equals(old, next, StringComparison.Ordinal)
            : string.Equals(before, after, StringComparison.Ordinal);

    /// <summary>
    /// Healthchecks' URL list, as its client reads it: the same number of URLs, each reaching the same address in the
    /// same order (the n-th key goes to the n-th URL). Never normalized as one URL: <see cref="Uri"/> would resolve
    /// <c>..</c> across the commas, so <c>http://a/p,http://evil/../q</c> would pass for <c>http://a/p,http://q</c>.
    /// Any entry that isn't a usable URL means the whole text must match exactly.
    /// </summary>
    private static bool SameAddressList(string before, string after)
    {
        var old = HealthChecksSettings.SplitList(before).Take(HealthChecksSettings.MaxInstances).ToList();
        var next = HealthChecksSettings.SplitList(after).Take(HealthChecksSettings.MaxInstances).ToList();
        var oldUris = old.Select(url => IntegrationServer.TryNormalize(url, out var uri) ? uri : null).ToList();
        var nextUris = next.Select(url => IntegrationServer.TryNormalize(url, out var uri) ? uri : null).ToList();
        if (oldUris.Contains(null) || nextUris.Contains(null))
        {
            return string.Equals(before, after, StringComparison.Ordinal);
        }

        return oldUris.Count == nextUris.Count &&
            oldUris.Zip(nextUris).All(pair => string.Equals(pair.First!.AbsoluteUri, pair.Second!.AbsoluteUri, StringComparison.Ordinal));
    }

    /// <summary>Homepage widgets: <see cref="IntegrationServer"/> drops spaces and trailing slashes.</summary>
    private static string? IntegrationAddress(string url) => IntegrationServer.TryNormalize(url, out var uri) ? uri.AbsoluteUri : null;

    /// <summary>
    /// Sonarr, Radarr, Lidarr: a comma-separated list that the client splits and normalizes entry by entry, each server
    /// getting the key in the same position. Normalizing the whole list as one URL would be wrong: dot segments collapse
    /// across the commas (<c>http://a/p/,http://evil/../q</c> reads like <c>http://a/p/,http://q</c>). Null when an entry
    /// is unusable, so the list then has to match exactly. Empty places count too: the keys pair with the URLs by
    /// position, so <c>,http://a</c> isn't <c>http://a</c>.
    /// </summary>
    private static string? ArrAddresses(string urls)
    {
        var addresses = new List<string>();
        foreach (var url in ArrSettings.Positions(urls))
        {
            if (url.Length == 0)
            {
                addresses.Add(string.Empty);
            }
            else if (!IntegrationServer.TryNormalize(url, out var uri))
            {
                return null;
            }
            else
            {
                addresses.Add(uri.AbsoluteUri);
            }
        }

        // Normalized URLs never hold a line break, so joining with one can't make two different lists read alike.
        return string.Join('\n', addresses);
    }

    /// <summary>Tautulli: like the other widgets, but of Organizr's comma separated URLs only the first is used.</summary>
    private static string? TautulliAddress(string url) => IntegrationAddress(Integrations.Tautulli.TautulliSettings.First(url));

    /// <summary>
    /// SABnzbd: the URL may be Organizr's comma-separated list, and the client only uses the first entry. Normalizing the
    /// whole list as one URL would let dot-segments after a comma (<c>http://a/q,/../p</c> reads as <c>http://a/p/</c>)
    /// hide where the key really goes.
    /// </summary>
    private static string? SabnzbdAddress(string url) => IntegrationAddress(SabnzbdSettings.FirstEntry(url));

    /// <summary>
    /// Jellyfin and Seerr: their clients send to <see cref="SsoUrls.Parse"/>'s address plus one trailing slash, which keeps
    /// spaces inside the path and doubled slashes, so <c>/media server/</c> and <c>/mediaserver/</c> differ.
    /// </summary>
    private static string? SsoAddress(string url) =>
        SsoUrls.Parse(url) is { } uri ? (uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/") : null;

    private static string Text(JsonNode? value) => SettingsMap.Scalar(value) as string ?? string.Empty;
}
