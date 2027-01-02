using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;

namespace HomePort.Web.Compat;

/// <summary>
/// A compat request body as Organizr reads it (docs/spec/api/index.md, "Request bodies"): POST takes JSON when the
/// content type says so and a form otherwise; PUT and DELETE only read JSON. Values are kept as text so the same
/// helpers parse <c>1</c>, <c>"1"</c> and <c>true</c>.
/// </summary>
internal sealed class CompatBody
{
    private readonly Dictionary<string, string?> _values;

    private CompatBody(Dictionary<string, string?> values, JsonElement? json)
    {
        _values = values;
        Json = json;
    }

    /// <summary>The parsed JSON body, when there was one (reorder requests send an array).</summary>
    public JsonElement? Json { get; }

    private static AdminError Unreadable { get; } = new(StatusCodes.Status400BadRequest, UnreadableMessage);

    public const string UnreadableMessage = "The request body can't be read as JSON, so nothing was done.";

    public bool IsEmpty => _values.Count == 0;

    /// <summary>Reads it. JSON that can't be read is refused (<see cref="ReadJsonAsync"/>).</summary>
    public static async Task<CompatBody> ReadAsync(HttpRequest request)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (IsJson(request))
        {
            if (await ReadJsonAsync(request) is not { } root)
            {
                return new CompatBody(values, null);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in root.EnumerateObject())
                {
                    values[property.Name] = AsText(property.Value);
                }
            }

            return new CompatBody(values, root);
        }

        if (HttpMethods.IsPost(request.Method) && request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
            foreach (var (key, value) in form)
            {
                values[key] = value.ToString();
            }
        }

        return new CompatBody(values, null);
    }

    /// <summary>The JSON sent, or null when nothing was, which has no fields, as Organizr reads it. JSON that can't be read is a 400.</summary>
    public static async Task<JsonElement?> ReadJsonAsync(HttpRequest request)
    {
        using var sent = new MemoryStream();
        await request.Body.CopyToAsync(sent, request.HttpContext.RequestAborted);
        return await ParseJsonAsync(request, sent);
    }

    /// <summary>The same for a body already read into <paramref name="sent"/>.</summary>
    public static async Task<JsonElement?> ParseJsonAsync(HttpRequest request, MemoryStream sent)
    {
        if (!sent.GetBuffer().AsSpan(0, (int)sent.Length).ContainsAnyExcept(" \t\r\n"u8))
        {
            return null;
        }

        sent.Position = 0;
        try
        {
            // From the stream, which may start with a byte order mark.
            using var document = await JsonDocument.ParseAsync(sent, cancellationToken: request.HttpContext.RequestAborted);
            return SettingsJson.HasBrokenText(document.RootElement) ? throw RequestBody.Refuse(request, Unreadable) : document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw RequestBody.Refuse(request, Unreadable);
        }
    }

    public bool Has(string key) => _values.ContainsKey(key);

    /// <summary>The value as sent, or null when absent or JSON null.</summary>
    public string? Text(string key) => _values.GetValueOrDefault(key);

    /// <summary>Organizr's 0/1 columns: false for absent, null, empty, <c>0</c> and <c>false</c>; true otherwise.</summary>
    public bool Flag(string key) =>
        Text(key)?.Trim() is { Length: > 0 } value &&
        value != "0" &&
        !value.Equals("false", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals("off", StringComparison.OrdinalIgnoreCase);

    /// <summary>An integer field; false when it's present but not a whole number (an empty string included).</summary>
    public bool TryInt(string key, out int value)
    {
        value = 0;
        return Text(key) is { } text && int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>When <paramref name="key"/> was sent: passes its trimmed text (null when empty) to <paramref name="set"/> and notes the key in <paramref name="changed"/>.</summary>
    public void ReadText(string key, ICollection<string> changed, Action<string?> set)
    {
        if (Has(key))
        {
            set(Text(key)?.Trim() is { Length: > 0 } value ? value : null);
            changed.Add(key);
        }
    }

    public void ReadFlag(string key, ICollection<string> changed, Action<bool> set)
    {
        if (Has(key))
        {
            set(Flag(key));
            changed.Add(key);
        }
    }

    /// <summary>Like <see cref="ReadText"/> for a whole number in [<paramref name="min"/>, <paramref name="max"/>]; anything else is a 422.</summary>
    public AdminError? ReadInt(string key, ICollection<string> changed, Action<int> set, int min = int.MinValue, int max = int.MaxValue)
    {
        if (!Has(key))
        {
            return null;
        }

        if (!TryInt(key, out var value) || value < min || value > max)
        {
            return AdminError.Invalid(key);
        }

        set(value);
        changed.Add(key);
        return null;
    }

    /// <summary>
    /// A reorder body: an array of <c>{"id": n, "order": n}</c>. Returns the valid elements before the first malformed
    /// one (those still apply, as in Organizr), whether one was malformed, and null when the body is empty or not an array.
    /// </summary>
    public (List<(int Id, int Order)> Items, bool Malformed)? ReadOrderList()
    {
        if (Json is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() == 0)
        {
            return null;
        }

        var items = new List<(int, int)>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Count() != 2 ||
                !TryNonZero(element, "id", out var id) || !TryNonZero(element, "order", out var order))
            {
                return (items, true);
            }

            items.Add((id, order));
        }

        return (items, false);
    }

    private static bool TryNonZero(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) &&
               AsText(property) is { } text &&
               int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) &&
               value != 0;
    }

    private static bool IsJson(HttpRequest request) =>
        request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true;

    private static string? AsText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => "1",
        JsonValueKind.False => "0",
        _ => value.GetRawText(),
    };
}
