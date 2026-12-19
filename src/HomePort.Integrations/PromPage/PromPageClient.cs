using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HomePort.Integrations.PromPage;

/// <summary>A service on the status page: its name, group, whether its query passes and its uptime percentage.</summary>
public sealed record PromPageService(string Name, string Group, bool Up, double? Uptime);

/// <summary>What PromPage answered: the status, and the services when it was a readable 2xx list.</summary>
public sealed record PromPageAnswer(HttpStatusCode Status, IReadOnlyList<PromPageService>? Services);

/// <summary>
/// PromPage's JSON API, <c>GET api/services</c> (from the project's public source): <c>{"services": [{"name": "...",
/// "group": "...", "status": true, "uptime": 99.9}]}</c>, with the last results PromPage collected. PromPage itself has
/// no authentication; the bearer token is for a proxy in front of it and is only sent when one is saved.
/// </summary>
public sealed class PromPageClient(HttpClient http)
{
    public const string ServicesPath = "api/services";

    public const int MaxResponseBytes = 2 * 1024 * 1024;

    public const int MaxServices = 1000;

    /// <summary>
    /// The services. Throws <see cref="HttpRequestException"/> when PromPage can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't finish answering in time; an answer that isn't a readable
    /// service list has no services.
    /// </summary>
    public async Task<PromPageAnswer> GetServicesAsync(string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ServicesPath);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new PromPageAnswer(answer.Status, answer.Body is null ? null : Parse(answer.Body));
    }

    /// <summary>The services in an answer, at most <see cref="MaxServices"/>; null when it isn't <c>{"services": [...]}</c>.</summary>
    internal static List<PromPageService>? Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("services", out var services) || services.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return [.. services.EnumerateArray().Where(service => service.ValueKind == JsonValueKind.Object).Take(MaxServices).Select(Service)];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PromPageService Service(JsonElement service) => new(
        Text(service, "name"),
        Text(service, "group"),
        service.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.True,
        service.TryGetProperty("uptime", out var uptime) && uptime.ValueKind == JsonValueKind.Number && uptime.TryGetDouble(out var value) &&
        double.IsFinite(value) ? Math.Clamp(value, 0, 100) : null);

    private static string Text(JsonElement element, string name)
    {
        var text = element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;
        return text.Length > 200 ? text[..200] : text;
    }
}
