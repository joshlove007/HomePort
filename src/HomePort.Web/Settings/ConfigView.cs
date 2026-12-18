using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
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
            if (SectionOf(sections, rule.Section).TryGetPropertyValue(rule.Property, out var stored))
            {
                config[rule.Key] = SettingsMap.ToConfigValue(rule, stored);
            }
            else if (rule.Default is not null)
            {
                config[rule.Key] = SettingsMap.ToConfigValue(rule, null);
            }
        }

        var ldap = SectionOf(sections, SettingsMap.LdapSection);
        config[SettingsMap.AuthBackendKey] = SettingsMap.Scalar(ldap["enabled"]) is true
            ? "ldap"
            : SettingsMap.Scalar(unmapped[SettingsMap.AuthBackendKey]) as string ?? string.Empty;
        config[SettingsMap.LdapTypeKey] = SettingsMap.LdapTypeFor(SettingsMap.Scalar(ldap["directoryType"]) as string);

        await AddWidgetsAsync(db, config, cancellationToken);
        await AddSecretsAsync(db, config, cancellationToken);
        // Organizr always shows the install secret masked; HomePort creates it the first time it's needed anyway.
        config[ConfigUpdate.HashKey] = SecretStore.Masked;
        return config;
    }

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
            return JsonNode.Parse(json) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static JsonObject SectionOf(Dictionary<string, JsonObject> sections, string name) =>
        sections.TryGetValue(name, out var section) ? section : [];

    /// <summary>A widget without a row reads as Organizr's default: off, group 1, its default position.</summary>
    private static async Task AddWidgetsAsync(HomePortDb db, SortedDictionary<string, JsonNode?> config, CancellationToken cancellationToken)
    {
        var items = await db.HomepageItems.AsNoTracking().OrderBy(i => i.Id).ToListAsync(cancellationToken);
        foreach (var widget in SettingsMap.Widgets)
        {
            var item = items.Find(i => i.Type == widget.Type);
            config[widget.EnabledKey] = item?.Enabled ?? false;
            config[widget.GroupKey] = item?.RequiredGroupId ?? GroupLevels.CoAdmin;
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
