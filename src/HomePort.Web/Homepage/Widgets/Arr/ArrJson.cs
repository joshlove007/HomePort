using System.Globalization;
using System.Text.Json;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// Careful reads from an *arr app's JSON: a value of the wrong kind, or one that's missing, reads as null instead of
/// throwing, and text is cut to <see cref="MaxText"/> characters.
/// </summary>
internal static class ArrJson
{
    public const int MaxText = 300;

    public static JsonElement? Object(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    public static string? Text(JsonElement? item, string name)
    {
        if (item is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > MaxText ? text[..MaxText] : text;
    }

    public static long? Whole(JsonElement? item, string name) =>
        item is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    /// <summary>A size or count that may come as a fraction: never negative, at most <see cref="long.MaxValue"/>.</summary>
    public static long Amount(JsonElement? item, string name)
    {
        if (item is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number) || number <= 0)
        {
            return 0;
        }

        return number >= long.MaxValue ? long.MaxValue : (long)number;
    }

    public static double? Number(JsonElement? item, string name) =>
        item is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    public static bool Flag(JsonElement? item, string name) =>
        item is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The calendar date at the start of a date or date-time string (<c>2026-12-18</c>, <c>2026-12-18T00:00:00Z</c>).</summary>
    public static DateOnly? Date(JsonElement? item, string name) =>
        Text(item, name) is { Length: >= 10 } text &&
        DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>A point in time; a string without an offset counts as UTC, as the *arr apps write them.</summary>
    public static DateTimeOffset? Instant(JsonElement? item, string name) =>
        Text(item, name) is { } text &&
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
            ? instant : null;

    /// <summary>The items of a list answer: the array itself, or the <c>records</c> of a paged answer.</summary>
    public static IEnumerable<JsonElement> Records(JsonElement body) =>
        body.ValueKind == JsonValueKind.Array ? body.EnumerateArray()
        : body.ValueKind == JsonValueKind.Object && body.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array ? records.EnumerateArray()
        : throw new JsonException("Not a list.");
}
