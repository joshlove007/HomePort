using System.Text.Json;
using System.Text.Json.Serialization;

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
    };

    /// <summary>
    /// The body as <typeparamref name="T"/> with the fields it gave (any case; <c>null</c> ones too), or the problem to
    /// answer instead.
    /// </summary>
    public static async Task<(T? Body, HashSet<string> Sent, IResult? Problem)> ReadAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : class
    {
        if (await Gate.Proxy.GateApiEndpoints.ReadTextAsync(request, Gate.Proxy.GateApiEndpoints.MaxBodyLength, cancellationToken) is not { } text)
        {
            return (null, [], AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The body is larger than 64,000 characters."));
        }

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, [], Invalid("Send a JSON object with the fields to set."));
            }

            var sent = document.RootElement.EnumerateObject().Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (document.RootElement.Deserialize<T>(Json), sent, null);
        }
        catch (JsonException e)
        {
            return (null, [], Invalid(e.Path is { Length: > 1 } path
                ? $"The body can't be read at {path}: an unknown field, a typo, or a value of the wrong kind (text, number, true/false, list)."
                : "That isn't JSON. Check the brackets, quotes and commas."));
        }
    }

    /// <summary>A <c>422</c> for a body that can't be used, with per-field messages when there are any.</summary>
    public static IResult Invalid(string title, IDictionary<string, string[]>? errors = null) =>
        AdminProblem.Result(StatusCodes.Status422UnprocessableEntity, "validation", title, errors);
}
