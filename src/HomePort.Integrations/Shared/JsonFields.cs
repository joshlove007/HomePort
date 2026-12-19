using System.Globalization;
using System.Text.Json;

namespace HomePort.Integrations;

/// <summary>
/// Reads fields of JSON an app sent without trusting it: a body that isn't JSON is null, and each reader gives null for
/// a missing field or one of another kind instead of throwing. Numbers sent as strings are read too.
/// </summary>
internal static class JsonFields
{
    public const int MaxText = 500;

    /// <summary>The body as JSON, or null when there's none or it isn't JSON (or nests deeper than 64 levels).</summary>
    public static JsonElement? Parse(byte[]? body)
    {
        if (body is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            return document.RootElement.Clone();
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return null;
        }
    }

    public static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    /// <summary>The objects in an array (anything else in it is skipped); none when it isn't an array.</summary>
    public static IEnumerable<JsonElement> Objects(JsonElement? array) =>
        array is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object) : [];

    /// <summary>A string, trimmed and cut to <paramref name="max"/> characters; null when missing, empty or not a string.</summary>
    public static string? Text(JsonElement element, string name, int max = MaxText) =>
        Get(element, name) is { ValueKind: JsonValueKind.String } value && value.GetString()?.Trim() is { Length: > 0 } text
            ? text.Length > max ? text[..max] : text
            : null;

    public static double? Number(JsonElement element, string name) => Get(element, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        { ValueKind: JsonValueKind.String } value when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) => number,
        _ => null,
    };

    public static long? Long(JsonElement element, string name) =>
        Number(element, name) is { } number && number is >= long.MinValue and <= long.MaxValue ? (long)Math.Round(number) : null;

    public static int? Int(JsonElement element, string name) =>
        Number(element, name) is { } number && number is >= int.MinValue and <= int.MaxValue ? (int)Math.Round(number) : null;

    public static bool? Bool(JsonElement element, string name) => Get(element, name)?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    /// <summary>A date and time as UTC; a value without an offset counts as UTC.</summary>
    public static DateTime? Date(JsonElement element, string name) =>
        DateTimeOffset.TryParse(Text(element, name, 40), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.UtcDateTime
            : null;
}
