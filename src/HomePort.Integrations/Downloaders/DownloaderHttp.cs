using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Integrations.Downloaders;

/// <summary>
/// The request and parsing plumbing the download client classes share. Everything an app sends is untrusted: a body
/// that can't be decoded is a failed request (<see cref="HttpRequestException"/>), one that isn't JSON reads as null,
/// and odd field values read as 0 or empty instead of throwing.
/// </summary>
public static class DownloaderHttp
{
    /// <summary>
    /// Sends the request and buffers the whole body (bounded by the client's timeout and buffer size). A body that can't
    /// be decoded (corrupt gzip or brotli: the handler throws InvalidDataException, InvalidOperationException or others)
    /// is thrown as <see cref="HttpRequestException"/>, like any response that couldn't be received. Cancellation and
    /// timeouts pass through as they are.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }
        catch (Exception exception) when (IsUndecodable(exception))
        {
            throw Undecodable(exception);
        }
    }

    /// <summary>The body as a JSON tree whose objects have all been read once, or null when it isn't (readable) JSON.</summary>
    public static async Task<JsonNode?> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUndecodable(exception))
        {
            throw Undecodable(exception);
        }

        try
        {
            var node = JsonNode.Parse(body);
            Materialize(node);
            return node;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Not JSON, or JSON that can't be read as a tree (a repeated property name throws ArgumentException).
            return null;
        }
    }

    /// <summary>A JSON request body.</summary>
    public static StringContent Json(JsonNode body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    }

    /// <summary>UTF-8 bytes as a JSON tree read like <see cref="ReadJsonAsync"/>, nested at most <paramref name="maxDepth"/> deep; null when it isn't.</summary>
    public static JsonNode? ParseJson(byte[] body, int maxDepth)
    {
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            var node = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = maxDepth });
            Materialize(node);
            return node;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>HTTP basic authentication, or null when there's neither a username nor a password.</summary>
    public static AuthenticationHeaderValue? Basic(string? username, string? password) =>
        string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password)
            ? null
            : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    /// <summary>A string field, or empty.</summary>
    public static string Text(JsonObject? json, string name) =>
        json?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    /// <summary>A number, or a number written as text (SABnzbd's <c>"1296.02"</c>); 0 when it's neither or not finite.</summary>
    public static double Number(JsonObject? json, string name)
    {
        if (json?[name] is not JsonValue value)
        {
            return 0;
        }

        if (value.TryGetValue<double>(out var number) ||
            (value.TryGetValue<string>(out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)))
        {
            return double.IsFinite(number) ? number : 0;
        }

        // A value HomePort made from a long (rTorrent's XML-RPC integers) only reads as a long.
        return value.TryGetValue<long>(out var whole) ? whole : 0;
    }

    /// <summary>
    /// A number from an app's JSON exactly as the app wrote it (a large byte counter keeps every digit), or null when it
    /// isn't a number or doesn't fit a finite double.
    /// </summary>
    public static JsonNode? RawNumber(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<double>(out var number) && double.IsFinite(number)
            ? value.DeepClone()
            : null;

    /// <summary>A byte count, speed or duration: negative reads as 0, anything past <see cref="long.MaxValue"/> as that.</summary>
    public static long Count(JsonObject? json, string name) => Clamp(Number(json, name));

    /// <summary>A non-negative whole number from a double, saturating at <see cref="long.MaxValue"/>.</summary>
    public static long Clamp(double number) => number >= long.MaxValue ? long.MaxValue : (long)Math.Max(number, 0);

    public static bool Flag(JsonObject? json, string name) =>
        json?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>Adds counts, stopping at <see cref="long.MaxValue"/> instead of overflowing.</summary>
    public static long SaturatingSum(IEnumerable<long> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var total = 0L;
        foreach (var value in values)
        {
            total = value > long.MaxValue - total ? long.MaxValue : total + Math.Max(value, 0);
        }

        return total;
    }

    /// <summary>A unix time in seconds, or null when it's missing, 0 or out of range.</summary>
    public static DateTimeOffset? UnixTime(JsonObject? json, string name)
    {
        var seconds = Number(json, name);
        return seconds is > 0 and < 253_402_300_800 ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;
    }

    /// <summary>
    /// A copy of <paramref name="source"/> with only <paramref name="fields"/> (those it has): what HomePort passes on
    /// of an app's object, so new fields an app adds (paths, passwords, URLs) never leak by default.
    /// </summary>
    public static JsonObject Pick(JsonObject source, IEnumerable<string> fields)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(fields);
        var copy = new JsonObject();
        foreach (var field in fields)
        {
            if (source.TryGetPropertyValue(field, out var value))
            {
                copy[field] = value?.DeepClone();
            }
        }

        return copy;
    }

    private static bool IsUndecodable(Exception exception) => exception is not (OperationCanceledException or HttpRequestException);

    private static HttpRequestException Undecodable(Exception inner) => new("The response couldn't be decoded.", inner);

    /// <summary>
    /// <see cref="JsonNode.Parse(string, JsonNodeOptions?, JsonDocumentOptions)"/> builds objects lazily and decodes
    /// strings only when they're read, so a repeated property name or an unpaired surrogate escape (<c>"\uD800"</c>) only
    /// throws then. Reading every object and string here makes that happen inside the parse's error handling instead of
    /// wherever the data is used.
    /// </summary>
    private static void Materialize(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                _ = value.GetValue<string>();
                break;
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
