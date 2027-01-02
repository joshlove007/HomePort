using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Settings;

/// <summary>
/// HomePort's settings as Organizr's flat config (docs/spec/api/settings.md). HomePort has no config.php: every key is
/// read through <see cref="SettingsMap"/> from its settings section (Organizr's default where it was never saved), the
/// homepage widgets, the secret store or the unmapped bag, over <see cref="ConfigDefaults"/>. Every secret-classified key
/// reads <see cref="SecretStore.Masked"/> when a value is stored and empty when not; no secret is ever read here.
/// </summary>
internal static class ConfigView
{
    public static async Task<SortedDictionary<string, JsonNode?>> ReadAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var sections = await ReadSectionsAsync(db, cancellationToken);
        var config = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (key, value) in ConfigDefaults.Values)
        {
            config[key] = JsonSerializer.SerializeToNode(value);
        }

        var unmapped = SectionOf(sections, SettingsMap.UnmappedSection);
        foreach (var (key, value) in unmapped)
        {
            // The bag never holds secrets (they go to the secret store), but never show one if it somehow did.
            config[key] = SettingsMap.IsSecretKey(key) || SettingsMap.ContainsSecret(value) ? SecretStore.Masked : value?.DeepClone();
        }

        foreach (var rule in SettingsMap.Settings)
        {
            if (ConfigValue(rule, SectionOf(sections, rule.Section)) is { } value)
            {
                config[rule.Key] = value;
            }
        }

        config[SettingsMap.AuthBackendKey] = AuthBackend(SectionOf(sections, SettingsMap.LdapSection), unmapped);
        config[SettingsMap.LdapTypeKey] = LdapType(SectionOf(sections, SettingsMap.LdapSection));

        await AddWidgetsAsync(db, config, cancellationToken);
        await AddSecretsAsync(db, config, cancellationToken);
        // Organizr always shows the install secret masked; HomePort creates it the first time it's needed anyway.
        config[ConfigUpdate.HashKey] = SecretStore.Masked;
        return config;
    }

    /// <summary>
    /// <paramref name="rule"/>'s key as the config reads it, or null when it's left out. A number the settings class keeps
    /// nullable reads empty while it's null ("not set", for example <c>oidcDefaultGroupId</c>: the group flagged default).
    /// </summary>
    internal static JsonNode? ConfigValue(SettingRule rule, JsonObject section)
    {
        if (TypedDefaults.IsNullableNumber(rule.Section, rule.Property) && section.TryGetPropertyValue(rule.Property, out var stored) && stored is null)
        {
            return string.Empty;
        }

        // Imported empty while no directory is used, which works as internal. Sent back, it has to be a word HomePort takes.
        if (rule is { Section: SettingsMap.LdapSection, Property: "mode" } && SettingsMap.Scalar(section[rule.Property]) is "")
        {
            return LdapSettings.Internal;
        }

        return Effective(rule, section) is { } value ? SettingsMap.ToConfigValue(rule, value) : null;
    }

    /// <summary>
    /// What HomePort runs with for <paramref name="rule"/>, in stored form: the saved property, else the typed settings
    /// class's default (<see cref="TypedDefaults"/>), else Organizr's default; null when there's none (the key is left out).
    /// </summary>
    private static JsonNode? Effective(SettingRule rule, JsonObject section)
    {
        if (section.TryGetPropertyValue(rule.Property, out var stored))
        {
            return stored ?? JsonValue.Create(string.Empty);
        }

        return TypedDefaults.Property(rule.Section, rule.Property)
            ?? (rule.Default is null ? null : SettingsMap.ToSetting(rule, rule.Default, out _));
    }

    /// <summary><c>authBackend</c>: <c>ldap</c> while the directory is on, else another backend kept in the unmapped bag, else empty.</summary>
    internal static string AuthBackend(JsonObject ldap, JsonObject unmapped) =>
        SettingsMap.Scalar(EffectiveProperty(ldap, SettingsMap.LdapSection, "enabled")) is true
            ? "ldap"
            : SettingsMap.Scalar(unmapped[SettingsMap.AuthBackendKey]) as string ?? string.Empty;

    internal static string LdapType(JsonObject ldap) =>
        SettingsMap.LdapTypeFor(SettingsMap.Scalar(EffectiveProperty(ldap, SettingsMap.LdapSection, "directoryType")) as string);

    private static JsonNode? EffectiveProperty(JsonObject section, string sectionName, string property) =>
        section.TryGetPropertyValue(property, out var stored) ? stored : TypedDefaults.Property(sectionName, property);

    /// <summary>What an unknown key reads as: its bag value, else Organizr's default from <see cref="ConfigDefaults"/>; null when neither.</summary>
    internal static JsonNode? Unmapped(string key, JsonObject unmapped) =>
        unmapped.TryGetPropertyValue(key, out var value)
            ? value
            : ConfigDefaults.Values.TryGetValue(key, out var fallback) ? JsonSerializer.SerializeToNode(fallback) : null;

    /// <summary>The settings rows as JSON objects, by section name.</summary>
    internal static async Task<Dictionary<string, JsonObject>> ReadSectionsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var rows = await db.Settings.AsNoTracking().ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.Name, row => Parse(row.Json), StringComparer.Ordinal);
    }

    internal static JsonObject Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            // Saving over it is refused (ConfigPlan).
            return Backups.SettingsCheck.HasBrokenText(document.RootElement) ? [] : JsonNode.Parse(json) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static JsonObject SectionOf(Dictionary<string, JsonObject> sections, string name) =>
        sections.TryGetValue(name, out var section) ? section : [];

    /// <summary>A widget without a row reads as Organizr's default: off, its default group (1 for most), its default position.</summary>
    private static async Task AddWidgetsAsync(HomePortDb db, SortedDictionary<string, JsonNode?> config, CancellationToken cancellationToken)
    {
        // The live row of a type is the first by order, then id, as the homepage picks it (HomepageGate, HomepageCards).
        var items = await db.HomepageItems.AsNoTracking().OrderBy(i => i.Order).ThenBy(i => i.Id).ToListAsync(cancellationToken);
        foreach (var widget in SettingsMap.Widgets)
        {
            var item = items.Find(i => i.Type == widget.Type);
            config[widget.EnabledKey] = item?.Enabled ?? false;
            config[widget.GroupKey] = item?.RequiredGroupId ?? widget.DefaultGroupId;
            foreach (var order in widget.OrderKeys)
            {
                config[order.Key] = item?.Order ?? order.Default;
            }
        }
    }

    private static async Task AddSecretsAsync(HomePortDb db, SortedDictionary<string, JsonNode?> config, CancellationToken cancellationToken)
    {
        var stored = (await db.Secrets.AsNoTracking().Select(s => s.Name).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        foreach (var rule in SettingsMap.Secrets)
        {
            config[rule.Key] = stored.Contains(rule.Name) ? SecretStore.Masked : string.Empty;
        }

        var prefix = SettingsMap.UnmappedSecretName(string.Empty);
        foreach (var name in stored.Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
        {
            config[name[prefix.Length..]] = SecretStore.Masked;
        }
    }
}
