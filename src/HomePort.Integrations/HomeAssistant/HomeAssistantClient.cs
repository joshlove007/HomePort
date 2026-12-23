using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.HomeAssistant;

/// <summary>An entity as Home Assistant reports it: its id, its name (<c>friendly_name</c>, else the id), its state and unit.</summary>
public sealed record HomeAssistantState(string EntityId, string Name, string State, string? Unit);

/// <summary>The home's name and Home Assistant's version, from <c>GET api/config</c>; null where it didn't say.</summary>
public sealed record HomeAssistantConfig(string? LocationName, string? Version);

/// <summary>
/// What Home Assistant answered: the status of <c>GET api/config</c>, its config when that was a readable 2xx answer, and
/// the entities asked for (one that Home Assistant doesn't know is left out).
/// </summary>
public sealed record HomeAssistantAnswer(HttpStatusCode Status, HomeAssistantConfig? Config, IReadOnlyList<HomeAssistantState> States);

/// <summary>
/// Home Assistant's REST API (developers.home-assistant.io, "REST API"): <c>GET api/config</c> and
/// <c>GET api/states/&lt;entity_id&gt;</c>, with a long-lived access token as the bearer token.
/// </summary>
public sealed partial class HomeAssistantClient(HttpClient http)
{
    public const int MaxEntities = 20;

    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>An entity id as Home Assistant writes them: <c>domain.object_id</c>, lower case, digits and underscores.</summary>
    public static bool IsEntityId(string? id) => id is not null && EntityId().IsMatch(id);

    /// <summary>
    /// The home's name and version, and the states of <paramref name="entityIds"/> (at most <see cref="MaxEntities"/>
    /// valid ids). Throws <see cref="HttpRequestException"/> when Home Assistant can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<HomeAssistantAnswer> GetAsync(string? token, IReadOnlyList<string> entityIds, CancellationToken cancellationToken)
    {
        var config = await SendAsync("api/config", token, cancellationToken);
        // Home Assistant's config always names its version: any other JSON (a proxy's error page) isn't it.
        if (config.Body is not { } body || Object(body) is not { } root || Text(root, "version") is null)
        {
            return new HomeAssistantAnswer(config.Status, null, []);
        }

        var states = new List<HomeAssistantState>();
        foreach (var id in entityIds.Where(IsEntityId).Distinct(StringComparer.Ordinal).Take(MaxEntities))
        {
            var answer = await SendAsync("api/states/" + id, token, cancellationToken);
            if (answer.Status == HttpStatusCode.NotFound)
            {
                // An entity Home Assistant doesn't know (renamed or removed) is left out.
                continue;
            }

            if (answer.Body is not { } stateBody || State(id, stateBody) is not { } state)
            {
                // Refused, down or not an entity: the card says so instead of showing the rest as if all were well.
                return new HomeAssistantAnswer(answer.Status, null, []);
            }

            states.Add(state);
        }

        return new HomeAssistantAnswer(config.Status, new HomeAssistantConfig(Text(root, "location_name"), Text(root, "version")), states);
    }

    private async Task<CappedAnswer> SendAsync(string path, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
    }

    /// <summary>The entity in a <c>GET api/states/&lt;id&gt;</c> answer; null when it isn't one.</summary>
    internal static HomeAssistantState? State(string id, byte[] body)
    {
        if (Object(body) is not { } root || Text(root, "state") is not { } state)
        {
            return null;
        }

        var attributes = root.TryGetProperty("attributes", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        var name = attributes.ValueKind == JsonValueKind.Object ? Text(attributes, "friendly_name") : null;
        var unit = attributes.ValueKind == JsonValueKind.Object ? Text(attributes, "unit_of_measurement") : null;
        return new HomeAssistantState(id, string.IsNullOrEmpty(name) ? id : name, state, string.IsNullOrEmpty(unit) ? null : unit);
    }

    // The root object of a JSON answer, cloned so it outlives the document; null when the answer isn't one.
    private static JsonElement? Object(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString()!.Trim();
        return text.Length > 200 ? text[..200] : text;
    }

    [GeneratedRegex("^[a-z0-9_]+\\.[a-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EntityId();
}
