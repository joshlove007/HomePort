using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace HomePort.Web.AdminApi;

/// <summary>
/// Reads a JSON object body for an admin API <c>POST</c>, <c>PATCH</c> or <c>PUT</c>: at most
/// <see cref="Gate.Proxy.GateApiEndpoints.MaxBodyLength"/> characters, no unknown fields, and the names of the fields it
/// gave, so a merge patch can tell "left out" from <c>null</c>.
/// </summary>
internal static class ApiBody
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { WithoutIgnored } },
    };

    // A field that's never in an answer is an unknown one in a body, not one that's quietly skipped.
    private static void WithoutIgnored(JsonTypeInfo type)
    {
        for (var i = type.Properties.Count - 1; i >= 0; i--)
        {
            if (type.Properties[i].AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true) is [JsonIgnoreAttribute { Condition: JsonIgnoreCondition.Always }])
            {
                type.Properties.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// The body as <typeparamref name="T"/> with the fields it gave (any case; <c>null</c> ones too), or the problem to
    /// answer instead.
    /// </summary>
    public static async Task<(T? Body, HashSet<string> Sent, IResult? Problem)> ReadAsync<T>(
        HttpRequest request, CancellationToken cancellationToken, int maxLength = Gate.Proxy.GateApiEndpoints.MaxBodyLength)
        where T : class
    {
        if (await Gate.Proxy.GateApiEndpoints.ReadTextAsync(request, maxLength, cancellationToken) is not { } text)
        {
            return (null, [], AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The body is larger than {maxLength:N0} characters.")));
        }

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, MaxDepth = 8 });
            var (body, sent, error) = Parse<T>(document.RootElement);
            return (body, sent, error is null ? null : Invalid(error));
        }
        catch (JsonException)
        {
            return (null, [], Invalid("That isn't JSON. Check the brackets, quotes and commas."));
        }
    }

    /// <summary>
    /// <paramref name="element"/> as <typeparamref name="T"/> with the fields it gave, as <see cref="ReadAsync{T}"/> reads a
    /// body (a plan's step carries one), or why it can't be used.
    /// </summary>
    public static (T? Body, HashSet<string> Sent, string? Error) Parse<T>(JsonElement element)
        where T : class
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return (null, [], "Send a JSON object with the fields to set.");
        }

        try
        {
            var sent = element.EnumerateObject().Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (element.Deserialize<T>(Json), sent, null);
        }
        catch (JsonException e)
        {
            return (null, [], e.Path is { Length: > 1 } path
                ? $"The body can't be read at {path}: an unknown field, a typo, or a value of the wrong kind (text, number, true/false, list)."
                : "That isn't JSON. Check the brackets, quotes and commas.");
        }
    }

    /// <summary>
    /// A <c>422</c> about one field, for code an admin page and the API share: the page shows <paramref name="message"/>,
    /// the API answers it under <c>errors</c> too.
    /// </summary>
    public static Admin.AdminError FieldError(string field, string message) =>
        new(StatusCodes.Status422UnprocessableEntity, message, new InvalidField(field));

    /// <summary>The JSON name of the field a refusal is about, in <see cref="Admin.AdminError.Data"/>.</summary>
    internal sealed record InvalidField(string Name);

    /// <summary>A <c>422</c> for a body that can't be used, with per-field messages when there are any.</summary>
    public static IResult Invalid(string title, IDictionary<string, string[]>? errors = null) =>
        AdminProblem.Result(StatusCodes.Status422UnprocessableEntity, "validation", title, errors);
}
