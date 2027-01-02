using System.Text.Json;
using System.Text.Json.Nodes;
using Nodes = System.Text.Json.Nodes;

namespace HomePort.Import;

// Lookups and value conversions, shared by the importer (config.php to settings) and the config routes (both ways).
// Nodes.JsonObject: the bare name means the ValueKind constant inside this class.
public static partial class SettingsMap
{
    /// <summary>Settings section with every config key nothing maps, kept verbatim (secrets excepted).</summary>
    public const string UnmappedSection = "unmapped";

    /// <summary>The settings section the <c>authBackend</c> and <c>ldapType</c> keys are worked out for in code.</summary>
    public const string LdapSection = "ldap";

    /// <summary>Organizr's sign-in backend: <c>ldap</c> turns <c>ldap.enabled</c> on; anything else HomePort doesn't support.</summary>
    public const string AuthBackendKey = "authBackend";

    /// <summary>Organizr's directory type, <c>ldap.directoryType</c> in HomePort (see <see cref="DirectoryTypes"/>).</summary>
    public const string LdapTypeKey = "ldapType";

    /// <summary>Organizr's <c>ldapType</c> values and HomePort's <c>ldap.directoryType</c> names.</summary>
    public static readonly IReadOnlyList<(string LdapType, string DirectoryType)> DirectoryTypes =
        [("1", "activeDirectory"), ("2", "openLdap"), ("3", "freeIpa")];

    /// <summary>The settings section a secret belongs to. An unmapped key may have dots of its own.</summary>
    public static string SectionOfSecret(string name) =>
        name == "signin.registrationPassword" ? "signin.selfservice"
        : name.StartsWith(UnmappedSection + ".", StringComparison.Ordinal) ? UnmappedSection
        : name[..Math.Max(name.LastIndexOf('.'), 0)];

    /// <summary>Where a secret-looking key nothing maps is kept in the secret store.</summary>
    public static string UnmappedSecretName(string key) => $"{UnmappedSection}.{key}";

    public static string DirectoryTypeFor(string? ldapType) =>
        DirectoryTypes.FirstOrDefault(t => t.LdapType == ldapType?.Trim()).DirectoryType ?? "activeDirectory";

    public static string LdapTypeFor(string? directoryType) =>
        DirectoryTypes.FirstOrDefault(t => t.DirectoryType == directoryType).LdapType ?? "1";

    public static SettingRule? FindSetting(string key) => Array.Find(Settings, rule => rule.Key == key);

    public static SecretRule? FindSecret(string key) => Array.Find(Secrets, rule => rule.Key == key);

    /// <summary>The widget whose enabled, group or order key <paramref name="key"/> is.</summary>
    public static WidgetRule? FindWidget(string key) =>
        Array.Find(Widgets, widget => widget.EnabledKey == key || widget.GroupKey == key || widget.OrderKeys.Any(order => order.Key == key));

    /// <summary>
    /// Whether a config key holds a secret (settings.md "Secret" column): it's stored in the secret store and never
    /// shown. Errs on the side of treating a key as secret.
    /// </summary>
    public static bool IsSecretKey(string key) => OrganizrConfig.IsSecret(key);

    /// <summary>
    /// Whether a JSON value holds a secret-looking property at any depth (the importer's rule for nested arrays), so
    /// it's kept whole in the secret store instead of the unmapped bag.
    /// </summary>
    public static bool ContainsSecret(JsonNode? value) => value switch
    {
        Nodes.JsonObject map => map.Any(entry => IsSecretKey(entry.Key) || ContainsSecret(entry.Value)),
        JsonArray items => items.Any(ContainsSecret),
        _ => false,
    };

    /// <summary>
    /// A config value (as config.php or a JSON body has it: text, bool, number) as the setting <paramref name="rule"/>
    /// stores. <paramref name="valid"/> is false when it isn't one (not a flag, not a whole number, not a JSON object);
    /// the result is then the rule's default (empty for a JSON object).
    /// </summary>
    public static JsonNode ToSetting(SettingRule rule, object? value, out bool valid)
    {
        valid = true;
        switch (rule.Kind)
        {
            case ValueKind.Flag:
                var flag = Loose.Bool(value);
                valid = flag is not null;
                return flag ?? rule.Default as bool? ?? false;
            case ValueKind.Number:
                var number = Loose.Int(value);
                valid = number is not null || string.IsNullOrWhiteSpace(Loose.Text(value));
                return number ?? rule.Default as int? ?? 0;
            case ValueKind.List:
                return new JsonArray([.. (Loose.Text(value) ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(item => (JsonNode)item)]);
            case ValueKind.JsonObject:
                var text = Loose.Text(value);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return new Nodes.JsonObject();
                }

                try
                {
                    if (Data.SettingsJson.Parse(text) is Nodes.JsonObject map)
                    {
                        return map;
                    }
                }
                catch (JsonException)
                {
                }

                valid = false;
                return new Nodes.JsonObject();
            case ValueKind.JsonText:
                var json = Loose.Text(value);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return string.Empty;
                }

                try
                {
                    if (Data.SettingsJson.Parse(json) is (JsonArray or Nodes.JsonObject) and var list)
                    {
                        return list.ToJsonString();
                    }
                }
                catch (JsonException)
                {
                }

                valid = false;
                return string.Empty;
            default:
                return Loose.Text(value) ?? string.Empty;
        }
    }

    /// <summary>
    /// The reverse of <see cref="ToSetting"/>: a stored setting as Organizr's config key would hold it (lists comma
    /// separated, objects as JSON text). A missing or unreadable value gives the rule's default.
    /// </summary>
    public static JsonNode ToConfigValue(SettingRule rule, JsonNode? stored)
    {
        var scalar = Scalar(stored);
        switch (rule.Kind)
        {
            case ValueKind.Flag:
                return Loose.Bool(scalar) ?? rule.Default as bool? ?? false;
            case ValueKind.Number:
                return Loose.Int(scalar) ?? rule.Default as int? ?? 0;
            case ValueKind.List:
                return stored is JsonArray items
                    ? string.Join(',', items.Select(item => Loose.Text(Scalar(item))).Where(item => !string.IsNullOrEmpty(item)))
                    : Loose.Text(scalar) ?? Loose.Text(rule.Default) ?? string.Empty;
            case ValueKind.JsonObject:
                return stored switch
                {
                    Nodes.JsonObject { Count: > 0 } map => map.ToJsonString(),
                    JsonValue => Loose.Text(scalar) ?? string.Empty,
                    _ => Loose.Text(rule.Default) ?? string.Empty,
                };
            default:
                return stored is Nodes.JsonObject or JsonArray ? stored.ToJsonString() : Loose.Text(scalar) ?? Loose.Text(rule.Default) ?? string.Empty;
        }
    }

    /// <summary>A JSON value as text, bool, long or double; null for JSON null, objects and arrays.</summary>
    public static object? Scalar(JsonNode? node)
    {
        if (node is not JsonValue)
        {
            return null;
        }

        var element = JsonSerializer.SerializeToElement(node);
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            // Separate arms: one conditional would make the whole number a double.
            JsonValueKind.Number when element.TryGetInt64(out var whole) => whole,
            JsonValueKind.Number => element.GetDouble(),
            _ => null,
        };
    }
}
