using System.Text.Json.Nodes;
using HomePort.Import;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.HealthChecks;
using HomePort.Integrations.JellyStat;
using HomePort.Integrations.RTorrent;
using HomePort.Integrations.Pihole;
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
    /// <see cref="Url"/> is the property holding that URL.
    /// <see cref="Resolve"/>, when set, works out the target from more than <c>url</c> (rTorrent's XML-RPC request URI,
    /// which an override replaces; JellyStat's internal URL, used instead of the URL when set): the text as typed and the
    /// address the client calls (null when unusable).
    /// </summary>
    internal sealed record Binding(
        string Section, string[] Secrets, string[] Files, Func<string, string?> Address, string Url = "url",
        Func<Func<string, JsonNode?>, (string Raw, string? Address)>? Resolve = null);

    public static IReadOnlyList<Binding> All { get; } =
    [
        new("homepage.qbittorrent", ["homepage.qbittorrent.password"], [], IntegrationAddress),
        new("homepage.unifi", ["homepage.unifi.password"], [], IntegrationAddress),
        new("homepage.plex", ["homepage.plex.token"], [], IntegrationAddress),
        new("homepage.ombi", ["homepage.ombi.apiKey"], [], IntegrationAddress),
        new("homepage.emby", ["homepage.emby.apiKey"], [], IntegrationAddress),
        // Comma-separated lists, one key each by position: compared entry by entry (EntryAddresses).
        new("homepage.sonarr", ["homepage.sonarr.token"], [], ArrAddresses),
        new("homepage.radarr", ["homepage.radarr.token"], [], ArrAddresses),
        new("homepage.lidarr", ["homepage.lidarr.token"], [], ArrAddresses),
        new("homepage.sabnzbd", ["homepage.sabnzbd.apiKey"], [], SabnzbdAddress),
        new("homepage.nzbget", ["homepage.nzbget.password"], [], IntegrationAddress),
        new("homepage.transmission", ["homepage.transmission.password"], [], IntegrationAddress),
        new("homepage.deluge", ["homepage.deluge.password"], [], IntegrationAddress),
        new("homepage.rtorrent", ["homepage.rtorrent.password"], [], IntegrationAddress, Resolve: RTorrentTarget),
        new("homepage.utorrent", ["homepage.utorrent.password"], [], IntegrationAddress),
        new("homepage.jdownloader", ["homepage.jdownloader.password"], [], IntegrationAddress),
        new("homepage.tautulli", ["homepage.tautulli.apiKey"], [], TautulliAddress),
        new("homepage.uptimekuma", ["homepage.uptimekuma.apiKey"], [], IntegrationAddress),
        new("homepage.healthchecks", ["homepage.healthchecks.apiKey"], [], HealthChecksAddresses),
        new("homepage.prompage", ["homepage.prompage.token"], [], IntegrationAddress),
        new("homepage.pihole", ["homepage.pihole.token"], [], PiholeAddresses),
        new("homepage.adguard", ["homepage.adguard.password"], [], IntegrationAddress),
        new("homepage.couchpotato", ["homepage.couchpotato.token"], [], ArrAddresses),
        new("homepage.sickrage", ["homepage.sickrage.token"], [], ArrAddresses),
        new("homepage.jellystat", ["homepage.jellystat.apiKey"], [], IntegrationAddress, Resolve: JellyStatTarget),
        new("homepage.jackett", ["homepage.jackett.apiKey"], [], IntegrationAddress),
        new("homepage.prowlarr", ["homepage.prowlarr.apiKey"], [], IntegrationAddress),
        new("homepage.octoprint", ["homepage.octoprint.apiKey"], [], IntegrationAddress),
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
        var next = Target(binding, after);
        return next.Raw.Trim().Length > 0 && (
            !SameAddress(Target(binding, before), next) ||
            Homepage.CertificateCheck.Weakens(
                (IsOn(before("disableCertCheck")), IsOn(before("useCustomCertificate"))),
                (IsOn(after("disableCertCheck")), IsOn(after("useCustomCertificate")))));
    }

    /// <summary>
    /// The importer's side of the rule (<see cref="KeepCredentialAddresses"/>): for each binding of <paramref name="section"/>
    /// with a credential HomePort keeps (one of <paramref name="storedSecrets"/>, or a file reference in the saved
    /// section, which wins at runtime whatever the import stores), the properties <see cref="NeedsSecretsAgain"/> reads
    /// (address, override, TLS options) go back to their saved values until the change no longer needs it. Returns a
    /// note for the report about each binding whose settings were kept.
    /// </summary>
    public static IReadOnlyList<string> KeepForImport(string section, JsonObject saved, JsonObject merged, IReadOnlySet<string> storedSecrets)
    {
        var notes = new List<string>();
        foreach (var binding in All.Where(b => b.Section == section))
        {
            var file = Array.Find(binding.Files, file => Text(saved[file]).Trim().Length > 0);
            if (file is null && !binding.Secrets.Any(storedSecrets.Contains))
            {
                continue;
            }

            var read = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<string>();
            JsonNode? After(string property)
            {
                read.Add(property);
                return ImportValue(section, merged, property);
            }

            // Every round puts back what the check read, until it passes; the saved settings themselves always do.
            while (NeedsSecretsAgain(binding, property => ImportValue(section, saved, property), After))
            {
                var differing = read.Where(property => !JsonNode.DeepEquals(saved[property], merged[property])).Order(StringComparer.Ordinal).ToList();
                if (differing.Count == 0)
                {
                    break;
                }

                foreach (var property in differing)
                {
                    if (saved.TryGetPropertyValue(property, out var value))
                    {
                        merged[property] = value?.DeepClone();
                    }
                    else
                    {
                        merged.Remove(property);
                    }

                    kept.Add(property);
                }
            }

            if (kept.Count > 0)
            {
                var why = file is null
                    ? "secrets weren't imported and the stored credential"
                    : $"HomePort reads the credential from the file named in {section}.{file}, which";
                notes.Add($"{section}: kept HomePort's saved {string.Join(", ", kept)} instead of Organizr's, because {why} would otherwise " +
                          "go to another address or with weaker TLS. To use Organizr's, change it on the admin page and enter the credential again.");
            }
        }

        return notes;
    }

    /// <summary>A property of a settings section as the config reads it (<see cref="ConfigView.ConfigValue"/>), else as stored.</summary>
    private static JsonNode? ImportValue(string section, JsonObject values, string property) =>
        Array.Find(SettingsMap.Settings, rule => rule.Section == section && rule.Property == property) is { } rule
            ? ConfigView.ConfigValue(rule, values)
            : values[property];

    /// <summary>Where the credentials go: the URL as typed and the address its client calls.</summary>
    private static (string Raw, string? Address) Target(Binding binding, Func<string, JsonNode?> read)
    {
        if (binding.Resolve is { } resolve)
        {
            return resolve(read);
        }

        var url = Text(read(binding.Url));
        return (url, binding.Address(url));
    }

    /// <summary>rTorrent: the XML-RPC request URI, the override (path and query kept) when set, else the URL plus RPC2.</summary>
    private static (string Raw, string? Address) RTorrentTarget(Func<string, JsonNode?> read)
    {
        var url = Text(read("url"));
        var endpoint = Text(read("urlOverride"));
        return (endpoint.Trim().Length > 0 ? endpoint : url, RTorrentSettings.EndpointFor(url, endpoint)?.AbsoluteUri);
    }

    /// <summary>
    /// JellyStat: the key goes to the internal URL when there is one, else to the URL (<see cref="JellyStatSettings.Server"/>).
    /// Compared as one target, so clearing the internal URL (which moves the key to the URL) counts as a new address.
    /// </summary>
    private static (string Raw, string? Address) JellyStatTarget(Func<string, JsonNode?> read)
    {
        var internalUrl = Text(read("internalUrl"));
        var target = internalUrl.Trim().Length > 0 ? internalUrl : Text(read("url"));
        return (target, IntegrationAddress(target));
    }

    /// <summary>The config key a secret is sent and read as.</summary>
    public static string KeyOf(string secretName) => Array.Find(SettingsMap.Secrets, rule => rule.Name == secretName)?.Key ?? secretName;

    private static bool IsOn(JsonNode? value) => SettingsMap.Scalar(value) is true;

    /// <summary>Whether both URLs reach the same address the way the binding's client reads them; unusable ones must match exactly.</summary>
    private static bool SameAddress((string Raw, string? Address) before, (string Raw, string? Address) after) =>
        before.Address is { } old && after.Address is { } next
            ? string.Equals(old, next, StringComparison.Ordinal)
            : string.Equals(before.Raw, after.Raw, StringComparison.Ordinal);

    /// <summary>Single-URL homepage widgets: <see cref="IntegrationServer"/> drops spaces and trailing slashes.</summary>
    private static string? IntegrationAddress(string url) => IntegrationServer.TryNormalize(url, out var uri) ? uri.AbsoluteUri : null;

    /// <summary>
    /// A comma-separated URL list, as the widgets with several servers read it: split first, then each entry normalized
    /// on its own, in order (the n-th key goes to the n-th URL). Never normalized as one URL: <see cref="Uri"/> would
    /// resolve <c>..</c> across the commas, so <c>http://a/p,http://evil/../q</c> would read like <c>http://a/p,http://q</c>.
    /// Null when an entry isn't a usable URL, so the list then has to match exactly. An empty entry is kept as an empty
    /// place (only <see cref="ArrSettings.Positions"/> keeps them).
    /// </summary>
    private static string? EntryAddresses(IEnumerable<string> entries)
    {
        var addresses = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.Length == 0)
            {
                addresses.Add(string.Empty);
            }
            else if (IntegrationAddress(entry) is { } address)
            {
                addresses.Add(address);
            }
            else
            {
                return null;
            }
        }

        // Normalized URLs never hold a line break, so joining with one can't make two different lists read alike.
        return string.Join('\n', addresses);
    }

    /// <summary>Sonarr, Radarr, Lidarr: empty places count, since the keys pair with the URLs by position (<c>,http://a</c> isn't <c>http://a</c>).</summary>
    private static string? ArrAddresses(string urls) => EntryAddresses(ArrSettings.Positions(urls));

    /// <summary>Healthchecks: the non-empty entries, as many as the client uses.</summary>
    private static string? HealthChecksAddresses(string urls) =>
        EntryAddresses(HealthChecksSettings.SplitList(urls).Take(HealthChecksSettings.MaxInstances));

    /// <summary>Pi-hole: the non-empty entries; with several, the stored passwords pair with them by position.</summary>
    private static string? PiholeAddresses(string urls) => EntryAddresses(PiholeSettings.Entries(urls));

    /// <summary>
    /// Tautulli: of Organizr's comma-separated URLs only the first is used. Normalizing the whole list as one URL would
    /// let dot-segments after a comma (<c>http://a/q,/../p</c> reads as <c>http://a/p/</c>) hide where the key really goes.
    /// </summary>
    private static string? TautulliAddress(string url) => IntegrationAddress(Integrations.Tautulli.TautulliSettings.First(url));

    /// <summary>SABnzbd: like Tautulli, the client only uses the first entry of the list.</summary>
    private static string? SabnzbdAddress(string url) => IntegrationAddress(SabnzbdSettings.FirstEntry(url));

    /// <summary>
    /// Jellyfin and Seerr: their clients send to <see cref="SsoUrls.Parse"/>'s address plus one trailing slash, which keeps
    /// spaces inside the path and doubled slashes, so <c>/media server/</c> and <c>/mediaserver/</c> differ.
    /// </summary>
    private static string? SsoAddress(string url) =>
        SsoUrls.Parse(url) is { } uri ? (uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/") : null;

    private static string Text(JsonNode? value) => SettingsMap.Scalar(value) as string ?? string.Empty;
}
