using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Data;

/// <summary>
/// The one place that parses the JSON of stored settings: those in the database, in a backup or brought by an import. .NET reads
/// names and texts late, so half a character (<c>\ud800</c> alone) parses and only throws wherever somebody looks at it, and a name
/// that's there twice throws in a <see cref="JsonObject"/>. Here everything is looked at straight away.
/// </summary>
public static class SettingsJson
{
    /// <summary>What a field is called whose own name can't be read.</summary>
    public const string NamelessField = "a field without a readable name";

    /// <summary>
    /// The whole text, read down to its last name. A <see cref="JsonException"/> and nothing else when that can't be done. Of a name
    /// that's there twice the last one counts, as for the settings classes.
    /// </summary>
    public static JsonNode? Parse(string json, JsonNodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        if (HasBrokenText(document.RootElement))
        {
            throw new JsonException("A name or a text has half a character in it.");
        }

        return Node(document.RootElement.Clone(), options);
    }

    /// <summary>As <see cref="Parse"/>, or null when it can't be read or isn't an object.</summary>
    public static JsonObject? ParseObject(string json, JsonNodeOptions? options = null)
    {
        try
        {
            return Parse(json, options) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// For reading what's left of settings one field at a time (<see cref="Fields"/>), and for the settings classes: only whether it's
    /// JSON is checked, so a name or a text in it may still be broken (<see cref="HasBrokenText(JsonElement)"/>).
    /// </summary>
    public static JsonDocument Open(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonDocument.Parse(json);
    }

    /// <summary>The fields of an object, each with whether all of it can be read. The name is null when it can't be read itself.</summary>
    public static IEnumerable<(string? Name, JsonElement Value, bool Readable)> Fields(JsonElement settings)
    {
        foreach (var field in settings.EnumerateObject())
        {
            var name = NameOf(field);
            yield return (name, field.Value, name is not null && !HasBrokenText(field.Value));
        }
    }

    /// <summary>Half a character in a name or a text, however deep: it's JSON, and reading or writing it throws.</summary>
    public static bool HasBrokenText(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                return Fields(value).Any(field => !field.Readable);
            case JsonValueKind.Array:
                return value.EnumerateArray().Any(HasBrokenText);
            case JsonValueKind.String:
                try
                {
                    return value.GetString() is null;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }

            default:
                return false;
        }
    }

    /// <summary>The same for a text. False when it isn't JSON at all.</summary>
    public static bool HasBrokenText(string json)
    {
        try
        {
            using var document = Open(json);
            return HasBrokenText(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? NameOf(JsonProperty field)
    {
        try
        {
            return field.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static JsonNode? Node(JsonElement value, JsonNodeOptions? options)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var map = new JsonObject(options);
                foreach (var field in value.EnumerateObject())
                {
                    map[field.Name] = Node(field.Value, options);
                }

                return map;
            case JsonValueKind.Array:
                return new JsonArray([.. value.EnumerateArray().Select(item => Node(item, options))]);
            default:
                return JsonValue.Create(value, options);
        }
    }
}
