using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>What one target answered: status, headers, cookies and the JSON body (if it was JSON).</summary>
public sealed record ResponseSnapshot
{
    public required string Target { get; init; }

    public required string RequestHost { get; init; }

    public required int Status { get; init; }

    /// <summary>Lower-case media type without parameters, or null when there was no body.</summary>
    public string? MediaType { get; init; }

    public required IReadOnlyDictionary<string, string> Headers { get; init; }

    public required IReadOnlyList<SetCookie> Cookies { get; init; }

    public required string Body { get; init; }

    public JsonNode? Json { get; init; }

    /// <summary>The response's own <c>Date</c>, so cookie lifetimes don't depend on clock skew between machines.</summary>
    public required DateTimeOffset Date { get; init; }

    public static async Task<ResponseSnapshot> ReadAsync(string target, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            headers[name] = string.Join(", ", values);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var requestPath = response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } uri ? uri.AbsolutePath : "/" + response.RequestMessage?.RequestUri?.OriginalString.TrimStart('/');
        return new ResponseSnapshot
        {
            Target = target,
            RequestHost = response.RequestMessage?.Headers.Host ?? response.RequestMessage?.RequestUri?.Host ?? "",
            Status = (int)response.StatusCode,
            MediaType = body.Length == 0 ? null : response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant(),
            Headers = headers,
            Cookies = response.Headers.TryGetValues("Set-Cookie", out var cookies) ? [.. cookies.Select(c => SetCookie.Parse(c, requestPath))] : [],
            Body = body,
            Json = TryParse(body),
            Date = response.Headers.Date ?? DateTimeOffset.UtcNow,
        };
    }

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>The node at a dotted path such as <c>response.data.action</c>; numeric segments index arrays.</summary>
    public JsonNode? Node(string path) => Find(Json, path);

    /// <summary>The value at <paramref name="path"/> as text: strings unquoted, anything else as JSON. Null when missing or null.</summary>
    public string? Value(string path) => Node(path) switch
    {
        null => null,
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        var node => node.ToJsonString(),
    };

    /// <summary>The cookies set (not deleted) in this response.</summary>
    public IEnumerable<SetCookie> CookiesSet() => Cookies.Where(c => !c.IsDeletion(Date));

    /// <summary>A <c>Cookie</c> request header carrying every cookie this response set, as a browser would send it back.</summary>
    public string CookieHeader() => string.Join("; ", CookiesSet().DistinctBy(c => c.Name).Select(c => $"{c.Name}={c.Value}"));

    public override string ToString() => $"{Target}: {Status} {MediaType} {(Body.Length > 600 ? Body[..600] + "..." : Body)}";

    internal static JsonNode? Find(JsonNode? node, string path)
    {
        foreach (var segment in path.Split('.'))
        {
            node = node switch
            {
                JsonObject obj => obj[segment],
                JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count => array[index],
                _ => null,
            };
        }

        return node;
    }

    private static JsonNode? TryParse(string body)
    {
        try
        {
            return body.Length == 0 ? null : JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
