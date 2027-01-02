using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.HealthChecks;
using HomePort.Integrations.JDownloader;
using HomePort.Integrations.JellyStat;
using HomePort.Integrations.RTorrent;
using HomePort.Integrations.Pihole;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Homepage.Widgets.Calendar;
using HomePort.Web.Mail;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Sso;

namespace HomePort.Web.Settings;

/// <summary>
/// The rule the widget settings pages, the sign-in page (the directory's lookup password) and the single sign-on
/// provider pages enforce, for every app whose stored credential HomePort sends to
/// a configured address (homepage widgets, single sign-on apps, the directory's bind account, OIDC client secrets): a
/// stored secret is only kept while the address stays the same and TLS isn't loosened. Otherwise whoever makes the
/// change must send the secret again (or clear it), so changing settings can never send a stored credential somewhere new.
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
    /// address the client calls (null when unusable). <see cref="Weakens"/>, when set, replaces the certificate options
    /// check (<c>disableCertCheck</c>, <c>useCustomCertificate</c>) with the section's own TLS rule. <see cref="Identity"/>
    /// names who the credentials belong to there (a user name, a client id): when the import keeps the saved address, it
    /// keeps these too, so a kept secret is never paired with Organizr's account. Null means <c>username</c>.
    /// </summary>
    internal sealed record Binding(
        string Section, string[] Secrets, string[] Files, Func<string, string?> Address, string Url = "url",
        Func<Func<string, JsonNode?>, (string Raw, string? Address)>? Resolve = null,
        Func<Func<string, JsonNode?>, Func<string, JsonNode?>, bool>? Weakens = null,
        string[]? Identity = null);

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
        new("homepage.jdownloader", ["homepage.jdownloader.password"], [], url => JDownloaderSettings.EndpointFor(url)?.AbsoluteUri),
        new("homepage.tautulli", ["homepage.tautulli.apiKey"], [], TautulliAddress),
        new("homepage.uptimekuma", ["homepage.uptimekuma.apiKey"], [], IntegrationAddress),
        new("homepage.ship", ["homepage.ship.metricsToken"], ["tokenFile"], IntegrationAddress),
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
        new("homepage.homeassistant", ["homepage.homeassistant.token"], [], IntegrationAddress),
        new("homepage.immich", ["homepage.immich.apiKey"], [], IntegrationAddress),
        new("homepage.nextcloud", ["homepage.nextcloud.token"], [], IntegrationAddress),
        new("sso.jellyfin", ["sso.jellyfin.apiKey"], ["apiKeyFile"], SsoAddress),
        new("sso.seerr", ["sso.seerr.apiKey", "sso.seerr.fallbackPassword"], ["apiKeyFile", "fallbackPasswordFile"], SsoAddress, Identity: ["fallbackUser"]),
        // The bind account's password goes to the directory's hosts, with LDAPS or StartTLS as set.
        new(SettingsMap.LdapSection, ["ldap.bindPassword"], [], IntegrationAddress, Resolve: LdapTarget, Weakens: LdapWeakens, Identity: ["bindUsername"]),
        // A client secret goes to the token endpoint the discovery document names.
        .. OidcPresets.All.Select(preset => new Binding(
            OidcProviderSettings.SectionFor(preset.Id), [OidcProviderSettings.SecretName(preset.Id)], ["clientSecretFile"], IntegrationAddress,
            Resolve: read => OidcTarget(preset, read), Weakens: static (_, _) => false, Identity: ["clientId", "tenantId"])),
    ];

    /// <summary>
    /// The mail server: its password goes to that host and port, as the kind of connection that's set. On its own, since the config
    /// API has no keys for it and the import keeps the saved server by itself.
    /// </summary>
    private static readonly Binding Mail = new(
        MailSettings.Section, [MailSettings.PasswordSecret], ["passwordFile"], static _ => null, Resolve: MailTarget);

    private static Binding Of(string section) => section == Mail.Section ? Mail : All.Single(b => b.Section == section);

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
    /// <param name="before">Null when nobody can tell where the secrets went or how: then no address is the same one.</param>
    public static bool NeedsSecretsAgain(Binding binding, Func<string, JsonNode?>? before, Func<string, JsonNode?> after)
    {
        var next = Target(binding, after);
        return next.Raw.Trim().Length > 0 &&
            (before is null || !SameAddress(Target(binding, before), next) || (binding.Weakens ?? CertificateOptionsWeaken)(before, after));
    }

    /// <summary>Whether one of <paramref name="fields"/> says where <paramref name="binding"/>'s secrets go, or how the certificate there is checked.</summary>
    public static bool DependsOn(Binding binding, IReadOnlySet<string> fields)
    {
        var any = false;
        JsonNode? Read(string property)
        {
            any |= fields.Contains(property);
            return null;
        }

        _ = Target(binding, Read);
        _ = (binding.Weakens ?? CertificateOptionsWeaken)(Read, Read);
        return any;
    }

    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The admin pages' side of the rule: whether saving <paramref name="after"/> over <paramref name="before"/> (the
    /// section's settings class, compared as <see cref="SettingsStore"/> stores it) needs <paramref name="section"/>'s
    /// stored secrets again. The page then refuses to keep a masked secret until it's typed again or cleared. While
    /// <paramref name="before"/> can't be read (<see cref="ReadableWhenDamaged.Damaged"/>), it has to be as it was read, not a copy:
    /// a field that says where the secrets went, or how, and can't be read makes every address another one.
    /// </summary>
    public static bool NeedsSecretsAgain(string section, object before, object after)
    {
        var binding = Of(section);
        var (old, next) = (Before(binding, before), Stored(after));
        return NeedsSecretsAgain(binding, old is null ? null : property => old[property], property => next[property]);
    }

    /// <summary>Whether nobody can tell any more where <paramref name="section"/>'s secrets went, or how. False for a section without any.</summary>
    public static bool IsUnknown(string section, ReadableWhenDamaged before) =>
        (section == Mail.Section ? Mail : All.FirstOrDefault(b => b.Section == section)) is { } binding && Before(binding, before) is null;

    /// <summary>A copy of <paramref name="settings"/> without the address of <paramref name="section"/>'s secrets, so whoever sets one again sends them again too.</summary>
    public static T WithoutAddress<T>(string section, T settings)
        where T : class, new()
    {
        var read = new HashSet<string>(StringComparer.Ordinal);
        _ = Target(Of(section), property =>
        {
            read.Add(property);
            return null;
        });
        var (copy, defaults) = (Stored(settings), Stored(new T()));
        foreach (var property in read)
        {
            copy[property] = defaults[property]?.DeepClone();
        }

        return copy.Deserialize<T>(StoredJson)!;
    }

    // What was stored, as far as it says where the secrets went and how; null when that can't be told. What a page shows for a field
    // that isn't stored is the strict choice, and the secrets went by the default.
    private static JsonObject? Before(Binding binding, object before)
    {
        var old = Stored(before);
        if (before is not ReadableWhenDamaged { Damaged: true } damaged)
        {
            return old;
        }

        if (damaged is not { Missing: { } missing, Lost: { } lost } || DependsOn(binding, lost.ToHashSet(StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        var defaults = Stored(Activator.CreateInstance(before.GetType())!);
        foreach (var property in defaults.Select(field => field.Key).Where(missing.Contains).ToList())
        {
            old[property] = defaults[property]?.DeepClone();
        }

        return old;
    }

    /// <summary>
    /// The same rule for a credential read from a file, as the admin pages save (or test) it: why <paramref name="after"/>
    /// can't keep the file reference <paramref name="before"/> has, or null when it may. The file wins over anything typed,
    /// so it has to be cleared and saved, then set again. A different file is a new choice and may go with the new address.
    /// </summary>
    public static string? FileProblem(string section, object before, object after)
    {
        var binding = Of(section);
        var (old, next) = (Stored(before), Stored(after));
        return Array.Find(binding.Files, file => FileOf(old, file).Length > 0 && FileOf(old, file) == FileOf(next, file)) is { } kept &&
               NeedsSecretsAgain(section, before, after)
            ? ReenterFile(FileWords(kept))
            : null;
    }

    public static string ReenterFile(string what) =>
        $"The {what} is read from a file. To send it to another address (or with a weaker certificate check), clear the file reference and save, then set it again. " +
        "That's also needed when HomePort can't read any more where it was sent.";

    /// <summary>
    /// What an audit entry adds about where <paramref name="section"/>'s credentials go and which file they're read from,
    /// when a save changes that: "; address https://a.example.com/ to https://b.example.com/; API key now read from
    /// file:/run/secrets/key". Empty when it doesn't. Never a secret: a user name or password in an address is left out, and
    /// a file is only named once it's one HomePort may read (<see cref="SecretFileRule"/> let it be saved).
    /// </summary>
    public static string AuditWords(string section, object before, object after)
    {
        var binding = All.Single(b => b.Section == section);
        var (old, next) = (Stored(before), Stored(after));
        var (from, to) = (Target(binding, property => old[property]), Target(binding, property => next[property]));
        var words = SameAddress(from, to) ? string.Empty : $"; address {Shown(from)} to {Shown(to)}";
        foreach (var file in binding.Files.Where(file => FileOf(old, file) != FileOf(next, file)))
        {
            words += FileAuditWords(FileWords(file), FileOf(next, file));
        }

        return words;
    }

    /// <summary>As <see cref="AuditWords"/>, for one file reference that changed to <paramref name="reference"/>.</summary>
    public static string FileAuditWords(string what, string reference) =>
        reference.Length == 0 ? $"; {what} no longer read from a file" : $"; {what} now read from {reference}";

    /// <summary>An address as the audit log names it: without a user name, password, query or fragment.</summary>
    public static string AddressForAudit(string? address) => string.IsNullOrWhiteSpace(address) ? "none"
        : Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? Cut(uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped))
        : "one that can't be used";

    private static string Shown((string Raw, string? Address) target) => AddressForAudit(target.Address ?? target.Raw);

    private static string Cut(string text) => text.Length > 300 ? text[..300] + "…" : text;

    private static string FileOf(JsonObject settings, string property) => Text(settings[property]).Trim();

    private static string FileWords(string property) => property switch
    {
        "tokenFile" => "metrics token",
        "apiKeyFile" => "API key",
        "fallbackPasswordFile" => "fallback password",
        "clientSecretFile" => "client secret",
        "passwordFile" => "password",
        _ => property,
    };

    private static JsonObject Stored(object settings) => JsonSerializer.SerializeToNode(settings, settings.GetType(), StoredJson) as JsonObject ?? [];

    private static bool CertificateOptionsWeaken(Func<string, JsonNode?> before, Func<string, JsonNode?> after) =>
        Homepage.CertificateCheck.Weakens(
            (IsOn(before("disableCertCheck")), IsOn(before("useCustomCertificate"))),
            (IsOn(after("disableCertCheck")), IsOn(after("useCustomCertificate"))));

    /// <summary>
    /// Whether <paramref name="after"/> (a section as stored) checks TLS less strictly than <paramref name="before"/>,
    /// by the same rule as <see cref="NeedsSecretsAgain(Binding, Func{string, JsonNode?}, Func{string, JsonNode?})"/>,
    /// address aside. False for a section without a binding. The security alerts use it.
    /// </summary>
    public static bool WeakensTls(string section, JsonObject before, JsonObject after) =>
        All.FirstOrDefault(b => b.Section == section) is { } binding &&
        ((binding.Weakens ?? CertificateOptionsWeaken)(property => before[property], property => after[property]) ||
         LeavesHttps(binding, property => before[property], property => after[property]));

    // An https address saved as plain http (a bare host counts as http, as SsoUrls reads it): no TLS at all any more.
    private static bool LeavesHttps(Binding binding, Func<string, JsonNode?> before, Func<string, JsonNode?> after) =>
        Target(binding, before).Address?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true &&
        Target(binding, after).Address?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// The importer's side of the rule (<see cref="KeepCredentialAddresses"/>): for each binding of <paramref name="section"/>
    /// with a credential HomePort keeps (one of <paramref name="storedSecrets"/>, or a file reference in the saved
    /// section, which wins at runtime whatever the import stores), the properties <see cref="NeedsSecretsAgain"/> reads
    /// (address, override, TLS options) go back to their saved values until the change no longer needs it. Returns each
    /// binding whose settings were kept, with every secret sent to that address, which the import then leaves as it is.
    /// </summary>
    public static IReadOnlyList<KeptAddress> KeepForImport(string section, JsonObject saved, JsonObject merged, IReadOnlySet<string> storedSecrets)
    {
        var notes = new List<KeptAddress>();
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
                    Restore(saved, merged, property);
                    kept.Add(property);
                }
            }

            if (kept.Count > 0)
            {
                foreach (var property in binding.Identity ?? ["username"])
                {
                    if (!JsonNode.DeepEquals(saved[property], merged[property]))
                    {
                        Restore(saved, merged, property);
                        kept.Add(property);
                    }
                }

                var why = file is null
                    ? "secrets weren't imported and the stored credential"
                    : $"HomePort reads the credential from the file named in {section}.{file}, which";
                notes.Add(new KeptAddress(
                    $"{section}: kept HomePort's saved {string.Join(", ", kept)} instead of Organizr's, because {why} would otherwise " +
                    "go to another address or with weaker TLS. To use Organizr's, change it on the admin page and enter the credential again.",
                    binding.Secrets));
            }
        }

        return notes;
    }

    /// <summary>
    /// The importer's loopback check (<see cref="ServerAddresses"/>): where HomePort's server sends for
    /// <paramref name="section"/> as <paramref name="settings"/> leave it. A section with a binding answers with the
    /// target <see cref="NeedsSecretsAgain"/> compares (JellyStat's internal URL, rTorrent's override, each directory
    /// server, the OIDC discovery URL), only the list entries its client uses (<see cref="UsedEntries"/>), and nothing
    /// for JellyStat shown as an iframe, which the server never calls. Sections without a credential name their
    /// server-side property: the mail server's host, the HealthChecks plugin's ping URL and its running items'
    /// addresses, else <c>url</c>.
    /// </summary>
    public static IReadOnlyList<ServerAddress> ServerAddressesForImport(string section, JsonObject settings)
    {
        JsonNode? Read(string property) => ImportValue(section, settings, property);
        if (section == JellyStatSettings.Section &&
            string.Equals(Text(Read("displayMode")).Trim(), JellyStatSettings.Iframe, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (section == SettingsMap.LdapSection)
        {
            // An entry can list several hosts, as the directory client reads it (LdapSettings).
            return [.. ListEntries(Read("hosts"))
                .SelectMany(entry => entry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(host => new ServerAddress("hosts", host))];
        }

        if (All.FirstOrDefault(b => b.Section == section) is not { } binding)
        {
            var property = section switch { "mail" => "host", HealthChecksPluginSettings.Section => "pingUrl", _ => "url" };
            List<ServerAddress> found = Text(Read(property)) is { Length: > 0 } address ? [new ServerAddress(property, address)] : [];
            if (section == HealthChecksPluginSettings.Section)
            {
                // The plugin requests each item's addresses itself, the internal one and the external one, for the items it runs.
                found.AddRange(HealthCheckItem.Parse(Text(Read("items")))
                    .Where(item => item.Runs)
                    .SelectMany(item => item.Urls())
                    .Select(url => new ServerAddress("items", url)));
            }

            return found;
        }

        var read = new List<string>();
        var raw = Target(binding, property =>
        {
            read.Add(property);
            return Read(property);
        }).Raw;
        if (raw.Trim().Length == 0)
        {
            return [];
        }

        // The property the target came from: the one holding exactly that text, else the first one set.
        var source = read.Find(property => Text(Read(property)) == raw) ?? read.Find(property => Text(Read(property)).Trim().Length > 0) ?? binding.Url;
        return [.. UsedEntries(section, raw).Where(entry => entry.Trim().Length > 0).Select(entry => new ServerAddress(source, entry))];
    }

    /// <summary>
    /// The entries of a URL list its client actually calls, each one whole: Tautulli and SABnzbd only the first,
    /// HealthChecks at most <see cref="HealthChecksSettings.MaxInstances"/>, every entry of a Sonarr-style or Pi-hole
    /// list; any other address as typed (a comma in it is part of the URL).
    /// </summary>
    private static IEnumerable<string> UsedEntries(string section, string raw) => section switch
    {
        Integrations.Tautulli.TautulliSettings.Section => [Integrations.Tautulli.TautulliSettings.First(raw)],
        SabnzbdSettings.Section => [SabnzbdSettings.FirstEntry(raw)],
        HealthChecksSettings.Section => HealthChecksSettings.SplitList(raw).Take(HealthChecksSettings.MaxInstances),
        PiholeSettings.Section => PiholeSettings.Entries(raw),
        _ when ArrListSections.Contains(section) => ArrSettings.Positions(raw),
        _ => [raw],
    };

    // The sections whose URL is a comma-separated list paired with their keys by position (ArrAddresses).
    private static readonly HashSet<string> ArrListSections =
        new(["homepage.sonarr", "homepage.radarr", "homepage.lidarr", "homepage.couchpotato", "homepage.sickrage"], StringComparer.Ordinal);

    /// <summary>
    /// The importer's loopback check for secrets that hold addresses (<see cref="SecretAddresses"/>): the iCal feeds the
    /// calendar reads (<see cref="CalendarSettings.Feeds"/>: the non-empty entries of its first places). Empty for any
    /// other secret.
    /// </summary>
    public static IReadOnlyList<string> SecretAddressesForImport(string secretName, string value) =>
        secretName == CalendarSettings.IcalSecret
            ? [.. new CalendarSettings().Feeds(CalendarSettings.Addresses(value)).Select(feed => feed.Url)]
            : [];

    private static void Restore(JsonObject saved, JsonObject merged, string property)
    {
        if (saved.TryGetPropertyValue(property, out var value))
        {
            merged[property] = value?.DeepClone();
        }
        else
        {
            merged.Remove(property);
        }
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
    /// The directory: exactly the endpoints the gateway binds to (<see cref="DirectoryIdentity.Endpoints"/>, as
    /// <see cref="HomePort.Web.Auth.LdapSettings.Endpoints"/> reads them): every usable host, in order, and the port, a
    /// default one (389, or 636 with LDAPS) included. Entries without a host are skipped there, so they are here too.
    /// Whether it's LDAPS or StartTLS is <see cref="LdapWeakens"/>'s.
    /// </summary>
    private static (string Raw, string? Address) LdapTarget(Func<string, JsonNode?> read)
    {
        var entries = ListEntries(read("hosts"));
        var (hosts, port, _) = DirectoryIdentity.Endpoints(entries, IsOn(read("useSsl")));
        var address = hosts.Length == 0
            ? null
            : string.Join(',', hosts.Select(host => host.ToLowerInvariant())) + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (string.Join(',', entries), address);
    }

    /// <summary>LDAP: dropping LDAPS and StartTLS both (a plain bind), or no longer checking the certificate.</summary>
    private static bool LdapWeakens(Func<string, JsonNode?> before, Func<string, JsonNode?> after) =>
        (LdapUsesTls(before) && !LdapUsesTls(after)) || (VerifiesCertificate(before) && !VerifiesCertificate(after));

    private static bool LdapUsesTls(Func<string, JsonNode?> read) =>
        DirectoryIdentity.Endpoints(ListEntries(read("hosts")), IsOn(read("useSsl"))).UseSsl || IsOn(read("useStartTls"));

    /// <summary>HomePort's own <c>verifyCertificate</c>, on unless it's saved as off.</summary>
    private static bool VerifiesCertificate(Func<string, JsonNode?> read) => SettingsMap.Scalar(read("verifyCertificate")) is not false;

    /// <summary>OIDC: the discovery URL sign-in fetches (<see cref="OidcPreset.DiscoveryUrlFor"/>), the token endpoint's source.</summary>
    private static (string Raw, string? Address) OidcTarget(OidcPreset preset, Func<string, JsonNode?> read)
    {
        var url = preset.DiscoveryUrlFor(new OidcProviderSettings { DiscoveryUrl = Text(read("discoveryUrl")), TenantId = Text(read("tenantId")) }) ?? string.Empty;
        return (url, Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : null);
    }

    private static (string Raw, string? Address) MailTarget(Func<string, JsonNode?> read)
    {
        var (host, port, security) = (Text(read("host")).Trim(), read("port")?.ToString(), Text(read("security")));
        return (host, host.Length == 0 ? null : $"{host.ToLowerInvariant()}:{port} ({security})");
    }

    /// <summary>A list setting as stored (an array) or as the config reads it (comma separated).</summary>
    private static List<string> ListEntries(JsonNode? value) =>
        value is JsonArray items ? [.. items.Select(item => SettingsMap.Scalar(item) as string ?? string.Empty)] : [Text(value)];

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
