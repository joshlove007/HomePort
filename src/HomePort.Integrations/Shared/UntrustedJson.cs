using System.Globalization;
using System.Text.Json.Nodes;

namespace HomePort.Integrations;

/// <summary>
/// Reads JSON from an app without trusting it: any body that can't be read (a corrupt compressed body, bad JSON, a
/// repeated property name) is an <see cref="IntegrationException"/>, and the field readers give null for anything that
/// isn't the expected kind instead of throwing.
/// </summary>
internal static class UntrustedJson
{
    public const int MaxText = 500;

    public static async Task<JsonNode?> ReadAsync(HttpResponseMessage response, string app, string step, CancellationToken cancellationToken, bool allowEmpty = false)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (allowEmpty && string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var node = JsonNode.Parse(text);
            Materialize(node);
            return node;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new IntegrationException(app, step, null);
        }
    }

    public static JsonNode? Get(JsonNode? node, string name) => (node as JsonObject)?[name];

    public static IEnumerable<JsonObject> Objects(JsonNode? node) => (node as JsonArray)?.OfType<JsonObject>() ?? [];

    public static int? Int(JsonNode? node, string name) =>
        Get(node, name) is JsonValue value && value.TryGetValue<long>(out var number) && number is >= int.MinValue and <= int.MaxValue ? (int)number : null;

    public static bool Bool(JsonNode? node, string name) => Get(node, name) is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>A string, cut to <paramref name="max"/> characters; null when missing, empty or not a string.</summary>
    public static string? Text(JsonNode? node, string name, int max = MaxText) =>
        Get(node, name) is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim() is { Length: > 0 } trimmed
            ? trimmed.Length > max ? trimmed[..max] : trimmed
            : null;

    public static DateTime? Date(JsonNode? node, string name) =>
        DateTime.TryParse(Text(node, name, 40), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? DateTime.SpecifyKind(date, DateTimeKind.Utc)
            : null;

    /// <summary>
    /// <see cref="JsonNode.Parse(string, JsonNodeOptions?, System.Text.Json.JsonDocumentOptions)"/> builds objects lazily, so a
    /// repeated property name only throws when the object is first read. Reading every object here makes that happen
    /// inside <see cref="ReadAsync"/>'s error handling.
    /// </summary>
    private static void Materialize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject json:
                foreach (var property in json)
                {
                    Materialize(property.Value);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Materialize(item);
                }

                break;
        }
    }
}
