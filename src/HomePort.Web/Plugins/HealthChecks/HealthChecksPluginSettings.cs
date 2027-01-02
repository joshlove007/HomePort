using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;

namespace HomePort.Web.Plugins.HealthChecks;

/// <summary>
/// The HealthChecks plugin's settings section <c>healthchecks</c> (docs/import.md). Not the HealthChecks homepage
/// widget (<c>homepage.healthchecks</c>), which reads check states from healthchecks.io's API.
/// </summary>
internal sealed class HealthChecksPluginSettings
{
    public const string Section = "healthchecks";

    public const string DefaultPingUrl = "https://hc-ping.com/";

    public const string DefaultSchedule = "*/5 * * * *";

    /// <summary><c>HEALTHCHECKS-enabled</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>HEALTHCHECKS-PingURL</c>: healthchecks.io's ping server or a self-hosted one.</summary>
    public string PingUrl { get; set; } = DefaultPingUrl;

    /// <summary><c>HEALTHCHECKS-all-items</c>: the services, as Organizr keeps them (JSON text, see <see cref="HealthCheckItem"/>).</summary>
    public string Items { get; set; } = string.Empty;

    /// <summary><c>HEALTHCHECKS-401-enabled</c>: a service answering 401 (asks for sign-in) counts as up.</summary>
    public bool UnauthorizedIsUp { get; set; }

    /// <summary><c>HEALTHCHECKS-403-enabled</c>: a service answering 403 counts as up.</summary>
    public bool ForbiddenIsUp { get; set; }

    /// <summary><c>HEALTHCHECKS-Auth-include</c>: the least privileged group that may start a run.</summary>
    public int RunGroupId { get; set; } = GroupLevels.CoAdmin;

    /// <summary><c>HEALTHCHECKS-cron-run-enabled</c>.</summary>
    public bool CronEnabled { get; set; }

    /// <summary><c>HEALTHCHECKS-cron-run-schedule</c>, five-field cron in the server's time zone.</summary>
    public string CronSchedule { get; set; } = DefaultSchedule;

    public static async Task<HealthChecksPluginSettings> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<HealthChecksPluginSettings>(Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new HealthChecksPluginSettings();
        }
    }
}

/// <summary>
/// One monitored service: its name, its check's id at the ping server, and the addresses HomePort requests. The
/// stored form is Organizr's JSON list; property names are matched without regard to case, and <c>url</c> is read as
/// the internal address.
/// </summary>
internal sealed partial class HealthCheckItem
{
    public const int MaxItems = 100;

    /// <summary>Organizr's config key for the list.</summary>
    public const string ConfigKey = "HEALTHCHECKS-all-items";

    public string Name { get; set; } = string.Empty;

    public string Uuid { get; set; } = string.Empty;

    public string? InternalUrl { get; set; }

    public string? ExternalUrl { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>The addresses to request: the internal one, then the external one.</summary>
    public IEnumerable<string> Urls() =>
        new[] { InternalUrl, ExternalUrl }.Where(url => !string.IsNullOrWhiteSpace(url)).Select(url => url!.Trim());

    /// <summary>Whether a run requests this item: switched on and nothing wrong with it.</summary>
    public bool Runs => Enabled && Problem() is null;

    /// <summary>A check id the ping URL can carry: a UUID, or a project ping key and a slug (<c>key/slug</c>).</summary>
    public static bool IsValidUuid(string? uuid) => uuid is not null && UuidPattern().IsMatch(uuid);

    /// <summary>What's wrong with this item, or null when it can run.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 100)
        {
            return "Give it a name of at most 100 characters";
        }

        if (!IsValidUuid(Uuid))
        {
            return "The check id should be a UUID, or a ping key and slug like abc123/backups";
        }

        var urls = Urls().ToList();
        if (urls.Count == 0)
        {
            return "Enter the address to check";
        }

        return urls.All(url => PluginNetwork.IsUsableUrl(url, out _))
            ? null
            : "Addresses must be http:// or https:// without a user name or password";
    }

    public static List<HealthCheckItem> Parse(string? json) => Read(json, out _);

    /// <summary>
    /// The stored list with every check id replaced by <see cref="SecretStore.Masked"/>, for people below Admin: an id
    /// alone lets anyone send pings, so it works like a password. Text that isn't a list is masked whole.
    /// </summary>
    public static string MaskIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json ?? string.Empty;
        }

        JsonNode? root;
        try
        {
            root = SettingsJson.Parse(json);
        }
        catch (JsonException)
        {
            return SecretStore.Masked;
        }

        var entries = root switch
        {
            JsonArray array => array.ToList(),
            JsonObject map => map.Select(pair => pair.Value).ToList(),
            _ => null,
        };
        if (entries is null)
        {
            return SecretStore.Masked;
        }

        foreach (var entry in entries)
        {
            if (entry is not JsonObject item)
            {
                continue;
            }

            foreach (var key in item.Select(pair => pair.Key).Where(key => FieldName(key) is "uuid" or "id" or "check").ToList())
            {
                item[key] = SecretStore.Masked;
            }
        }

        return root!.ToJsonString();
    }

    private static string FieldName(string key) =>
        key.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    /// <summary>
    /// The list when every entry is an object HomePort can run (<see cref="Problem"/>), there are at most
    /// <see cref="MaxItems"/> and it's JSON at all; empty text is an empty list. For lists someone sends, not imported ones.
    /// </summary>
    public static bool TryParseStrict(string? json, out List<HealthCheckItem> items)
    {
        items = Read(json, out var clean);
        return clean && items.All(item => item.Problem() is null);
    }

    private static List<HealthCheckItem> Read(string? json, out bool clean)
    {
        clean = true;
        var items = new List<HealthCheckItem>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return items;
        }

        JsonNode? root;
        try
        {
            root = SettingsJson.Parse(json);
        }
        catch (JsonException)
        {
            clean = false;
            return items;
        }

        // A list, or an object keyed by anything (PHP arrays sometimes come out that way).
        var entries = root switch
        {
            JsonArray array => array.ToList(),
            JsonObject map => map.Select(pair => pair.Value).ToList(),
            _ => [],
        };
        clean = root is JsonArray or JsonObject && entries.Count <= MaxItems && entries.All(entry => entry is JsonObject);
        foreach (var entry in entries.OfType<JsonObject>().Take(MaxItems))
        {
            // Two spellings of one field (uuid and UUID, internalURL and internal_url): the first wins, and a list
            // someone sends that way is refused.
            var fields = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in entry)
            {
                if (!fields.TryAdd(FieldName(key), value))
                {
                    clean = false;
                }
            }

            string? Text(params string[] names) =>
                names.Select(name => fields.GetValueOrDefault(name)).FirstOrDefault(value => value is JsonValue) is JsonValue value
                    ? value.ToString().Trim()
                    : null;
            var enabled = fields.GetValueOrDefault("enabled") is JsonValue flag
                ? flag.ToString().Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes"
                : true;
            items.Add(new HealthCheckItem
            {
                Name = Text("name") ?? string.Empty,
                Uuid = Text("uuid", "id", "check") ?? string.Empty,
                InternalUrl = Text("internalurl", "internal", "url"),
                ExternalUrl = Text("externalurl", "external"),
                Enabled = enabled,
            });
        }

        return items;
    }

    public static string Serialize(IEnumerable<HealthCheckItem> items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            array.Add(new JsonObject
            {
                ["name"] = item.Name.Trim(),
                ["uuid"] = item.Uuid.Trim(),
                ["internalURL"] = string.IsNullOrWhiteSpace(item.InternalUrl) ? string.Empty : item.InternalUrl.Trim(),
                ["externalURL"] = string.IsNullOrWhiteSpace(item.ExternalUrl) ? string.Empty : item.ExternalUrl.Trim(),
                ["enabled"] = item.Enabled,
            });
        }

        return array.Count == 0 ? string.Empty : array.ToJsonString();
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}(/[A-Za-z0-9_-]{1,64})?$", RegexOptions.CultureInvariant)]
    private static partial Regex UuidPattern();
}
