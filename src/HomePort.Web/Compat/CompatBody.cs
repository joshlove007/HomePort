using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;

namespace HomePort.Web.Compat;

/// <summary>
/// A compat request body as Organizr reads it (docs/spec/api/index.md, "Request bodies"): POST takes JSON when the
/// content type says so and a form otherwise; PUT and DELETE only read JSON. JSON sent as anything else is read too, where
/// Organizr sees nothing: it's what a script sends that forgot the content type. Values are kept as text so the same
/// helpers parse <c>1</c>, <c>"1"</c> and <c>true</c>.
/// </summary>
internal sealed class CompatBody
{
    private readonly Dictionary<string, string?> _values;

    private readonly bool _notFields;

    // Fields that were there more than once; only the last one counts.
    private HashSet<string> _repeated = [];

    private bool _hasFiles;

    private CompatBody(Dictionary<string, string?> values, JsonElement? json, bool notFields = false)
    {
        _values = values;
        Json = json;
        _notFields = notFields;
    }

    /// <summary>The parsed JSON body, when there was one (reorder requests send an array).</summary>
    public JsonElement? Json { get; }

    private static AdminError Unreadable { get; } = new(StatusCodes.Status400BadRequest, UnreadableMessage);

    public const string UnreadableMessage = "The request body can't be read as JSON, so nothing was done.";

    private static AdminError UnreadableForm { get; } = new(StatusCodes.Status400BadRequest, UnreadableFormMessage);

    private static AdminError NotFields { get; } = new(StatusCodes.Status400BadRequest, NotFieldsMessage);

    public const string NotFieldsMessage = "The request body has to be a JSON object or a form with this route's own fields, so nothing was done.";

    public const string UnreadableFormMessage = "The form can't be read, so nothing was done.";

    public bool IsEmpty => _values.Count == 0;

    /// <summary>Reads it. JSON that can't be read is refused (<see cref="ReadJsonAsync"/>).</summary>
    public static async Task<CompatBody> ReadAsync(HttpRequest request)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var (isJson, isEmpty) = await LookAsync(request);
        if (isJson)
        {
            if (await ReadJsonAsync(request) is not { } root)
            {
                return new CompatBody(values, null);
            }

            HashSet<string> repeated = new(StringComparer.Ordinal);
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in root.EnumerateObject())
                {
                    if (!values.TryAdd(property.Name, AsText(property.Value)))
                    {
                        values[property.Name] = AsText(property.Value);
                        repeated.Add(property.Name);
                    }
                }
            }

            // An empty list or text is how some clients send no fields.
            var nothing = root.ValueKind is JsonValueKind.Object or JsonValueKind.Null || (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 0) ||
                (root.ValueKind == JsonValueKind.String && root.GetString() is "");
            return new CompatBody(values, root, notFields: !nothing) { _repeated = repeated };
        }

        if (HttpMethods.IsPost(request.Method) && request.HasFormContentType)
        {
            var form = await ReadFormAsync(request);
            foreach (var (key, value) in form)
            {
                values[key] = value.ToString();
            }

            return new CompatBody(values, null, notFields: values.Keys.Any(LooksLikeJson))
            {
                _repeated = [.. form.Where(field => field.Value.Count > 1).Select(field => field.Key)], _hasFiles = form.Files.Count > 0,
            };
        }

        return new CompatBody(values, null, notFields: !isEmpty);
    }

    /// <summary>
    /// The same, and a body in the wrong form is refused (a 400): one that isn't fields (a list, say), has none of the route's own
    /// <paramref name="fields"/>, has one of them in other capitals or more than once, or has files. An empty one is fine, and so are
    /// other fields next to the route's own.
    /// </summary>
    public static async Task<CompatBody> ReadFieldsAsync(HttpRequest request, params IReadOnlyCollection<string> fields)
    {
        var body = await ReadAsync(request);
        // Organizr's own pages send it with everything.
        var sent = body._values.Keys.Where(key => !key.Equals("formKey", StringComparison.OrdinalIgnoreCase)).ToList();
        var none = sent.Count > 0 && !sent.Exists(fields.Contains);
        var otherCapitals = sent.Exists(key => !fields.Contains(key) && fields.Contains(key, StringComparer.OrdinalIgnoreCase));
        return body._notFields || body._hasFiles || none || otherCapitals || body._repeated.Overlaps(fields) ? throw RequestBody.Refuse(request, NotFields) : body;
    }

    /// <summary>The form sent; one that can't be read (cut off, or a name that's too long) is a 400.</summary>
    public static async Task<IFormCollection> ReadFormAsync(HttpRequest request)
    {
        try
        {
            return await request.ReadFormAsync(request.HttpContext.RequestAborted);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException and not BadHttpRequestException && !request.HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw RequestBody.Refuse(request, UnreadableForm);
        }
    }

    /// <summary>
    /// Whether the body is JSON, by its content type or else by how it starts, and whether there's nothing in it. Leaves it to be read
    /// from its start.
    /// </summary>
    public static async Task<(bool IsJson, bool IsEmpty)> LookAsync(HttpRequest request)
    {
        if (IsJson(request))
        {
            return (true, false);
        }

        // Every request to /api/v2 that isn't a GET has one.
        if (request.Body is not RequestBody body)
        {
            return (false, request.ContentLength is null or 0);
        }

        var first = First((await body.PeekAsync(Skipped, request.HttpContext.RequestAborted)).Span);
        return (first is (byte)'{' or (byte)'[', first is null);
    }

    /// <summary>The same for a body already read into <paramref name="sent"/>.</summary>
    public static bool IsJsonBody(HttpRequest request, MemoryStream sent) =>
        IsJson(request) || First(sent.GetBuffer().AsSpan(0, (int)sent.Length)) is (byte)'{' or (byte)'[';

    private static readonly byte[] Blanks = [0x20, 0x09, 0x0D, 0x0A];

    // Those and a byte order mark.
    private static readonly byte[] Skipped = [.. Blanks, 0xEF, 0xBB, 0xBF];

    private static byte? First(ReadOnlySpan<byte> sent) =>
        sent.IndexOfAnyExcept(Skipped) is var at and >= 0 ? sent[at] : null;

    // JSON that was encoded as a form's name.
    private static bool LooksLikeJson(string key) => key.AsSpan().TrimStart() is ['{' or '[', ..];

    /// <summary>The JSON sent, or null when nothing was, which has no fields, as Organizr reads it. JSON that can't be read is a 400.</summary>
    public static async Task<JsonElement?> ReadJsonAsync(HttpRequest request)
    {
        if (request.Body is RequestBody body)
        {
            // Drops the blanks in front rather than collecting them.
            await body.PeekAsync(Blanks, request.HttpContext.RequestAborted);
        }

        using var sent = new MemoryStream();
        await request.Body.CopyToAsync(sent, request.HttpContext.RequestAborted);
        return await ParseJsonAsync(request, sent);
    }

    /// <summary>The same for a body already read into <paramref name="sent"/>.</summary>
    public static async Task<JsonElement?> ParseJsonAsync(HttpRequest request, MemoryStream sent)
    {
        if (!sent.GetBuffer().AsSpan(0, (int)sent.Length).ContainsAnyExcept(Blanks))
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
