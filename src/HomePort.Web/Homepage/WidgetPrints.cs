using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Homepage;

/// <summary>
/// A fingerprint of everything saved that decides what a widget asks and whom: its settings section, the others it reads
/// (<see cref="HomepageWidgetAttribute.AlsoReads"/>), their secrets as they're stored (encrypted), files that hold a key,
/// and the custom CA where it's used. How often the card refreshes isn't part of it. An answer only says something about
/// a widget while its fingerprint is still the same (<see cref="WidgetHealth"/>). It's keyed with a random key of this
/// process and stays in memory: never logged, saved or sent anywhere.
/// </summary>
internal sealed class WidgetPrints(HomepageWidgets widgets, IServiceScopeFactory scopes, IOptions<IntegrationHttpOptions> http)
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Asks the gate (<see cref="HomepageGate"/>) to note the fingerprint for this request's load. It reads it in the same
    /// snapshot as the settings the load uses. A load that never got past the gate has none.
    /// </summary>
    public static WantedPrint Want(HttpContext http, string type)
    {
        var wanted = new WantedPrint(type);
        http.Items[typeof(WantedPrint)] = wanted;
        return wanted;
    }

    public static WantedPrint? WantedBy(HttpContext http, string type) =>
        http.Items[typeof(WantedPrint)] is WantedPrint wanted && wanted.Type == type ? wanted : null;

    /// <summary>The fingerprint now, or null for a widget that doesn't exist.</summary>
    public async Task<string?> ReadAsync(HomePortDb db, string type, CancellationToken cancellationToken)
    {
        if (widgets.Find(type) is not { } widget)
        {
            return null;
        }

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var section in Sections(widget))
        {
            var below = section + ".";
            foreach (var row in await db.Settings.AsNoTracking().Where(s => s.Name == section || s.Name.StartsWith(below)).Select(s => new { s.Name, s.Json }).ToListAsync(cancellationToken))
            {
                settings[row.Name] = row.Json;
            }

            foreach (var row in await db.Secrets.AsNoTracking().Where(s => s.Name.StartsWith(below)).Select(s => new { s.Name, s.ProtectedValue }).ToListAsync(cancellationToken))
            {
                secrets[row.Name] = row.ProtectedValue;
            }
        }

        return Print(widget, settings, secrets);
    }

    /// <summary>Every widget's fingerprint now, by type.</summary>
    public async Task<IReadOnlyDictionary<string, string>> ReadAllAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var settings = await db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Name, s => s.Json, StringComparer.Ordinal, cancellationToken);
        var secrets = await db.Secrets.AsNoTracking().ToDictionaryAsync(s => s.Name, s => s.ProtectedValue, StringComparer.Ordinal, cancellationToken);
        return widgets.All.ToDictionary(widget => widget.Type, widget => Print(widget, settings, secrets), StringComparer.Ordinal);
    }

    /// <summary>
    /// <paramref name="print"/>, taken before a load, if the load may decide the widget's status: null when the settings
    /// were replaced while it ran, so a late answer from the old address doesn't push out one from the new. Only read
    /// again when it isn't the fingerprint of the latest outcome, which is rare.
    /// </summary>
    public async Task<string?> IfCurrentAsync(string type, string? print, WidgetHealth health)
    {
        if (print is null || health.Snapshot().GetValueOrDefault(type)?.Latest?.Print == print)
        {
            return print;
        }

        try
        {
            // A scope of its own: parts of a load that failed may still be using the request's database.
            await using var scope = scopes.CreateAsyncScope();
            return await ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), type, CancellationToken.None) == print ? print : null;
        }
        catch (DbException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Sections(HomepageWidgetInfo widget) => [widget.SettingsSection, .. widget.Attribute.AlsoReads];

    private string Print(HomepageWidgetInfo widget, Dictionary<string, string> settings, Dictionary<string, string> secrets)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        var customCa = false;
        foreach (var section in Sections(widget))
        {
            foreach (var (name, json) in Of(settings, section))
            {
                Add(name);
                foreach (var (property, value) in Properties(json))
                {
                    // How often a card loads says nothing about whether it can.
                    if (property.EndsWith("refreshMs", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    Add(property);
                    Add(value?.ToJsonString() ?? "null");
                    if (value is JsonValue text && text.TryGetValue<string>(out var path) && property.EndsWith("File", StringComparison.OrdinalIgnoreCase))
                    {
                        Add(Written(path.Trim().StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? path.Trim()["file:".Length..] : path.Trim()));
                    }

                    customCa |= property.EndsWith("useCustomCertificate", StringComparison.OrdinalIgnoreCase) && value?.GetValueKind() == JsonValueKind.True;
                }
            }

            foreach (var (name, value) in Of(secrets, section))
            {
                Add(name);
                Add(value);
            }
        }

        if (customCa && http.Value.CustomCaPath is { } ca)
        {
            Add(Written(ca));
        }

        return Convert.ToHexString(hash.GetHashAndReset());

        void Add(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            // With its length, so what one value ends with can't pass for the start of the next.
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> Of(Dictionary<string, string> rows, string section) =>
        rows.Where(row => row.Key == section || row.Key.StartsWith(section + ".", StringComparison.Ordinal)).OrderBy(row => row.Key, StringComparer.Ordinal);

    private static List<KeyValuePair<string, JsonNode?>> Properties(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject section ? [.. section.OrderBy(property => property.Key, StringComparer.Ordinal)] : [];
        }
        catch (JsonException)
        {
            return [new(json, null)];
        }
    }

    // When a file was last written, which changes when the key or certificate in it is replaced.
    private static string Written(string path)
    {
        try
        {
            return path.Length == 0 || !File.Exists(path) ? "-" : File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "-";
        }
    }
}

/// <summary>The fingerprint a request's data load wants noted (<see cref="WidgetPrints.Want"/>).</summary>
internal sealed class WantedPrint(string type)
{
    public string Type { get; } = type;

    public string? Print { get; set; }
}
