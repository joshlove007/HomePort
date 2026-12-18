using System.Globalization;
using System.Net;
using System.Text.Json;

namespace HomePort.Integrations.HealthChecks;

/// <summary>
/// A check as the Management API lists it. Only display fields are kept: the ping, update, pause and resume URLs (and
/// <c>unique_key</c>) work as credentials and never leave this class.
/// </summary>
public sealed record HealthCheck(
    string Name, string Slug, IReadOnlyList<string> Tags, string Description, string Status, bool Started,
    DateTimeOffset? LastPing, DateTimeOffset? NextPing, long? Pings, long? GraceSeconds);

/// <summary>What healthchecks answered: the status, and the checks when it was a readable 2xx list.</summary>
public sealed record HealthChecksAnswer(HttpStatusCode Status, IReadOnlyList<HealthCheck>? Checks);

/// <summary>
/// The healthchecks.io Management API's "list checks" call, from its public documentation: <c>GET</c> on the checks
/// endpoint (<c>https://healthchecks.io/api/v1/checks/</c> or a self-hosted one) with the project's API key in
/// <c>X-Api-Key</c> (read-only keys work), optionally filtered with <c>?tag=a&amp;tag=b</c> (checks with all of them).
/// The answer is <c>{"checks": [...]}</c>.
/// </summary>
public sealed class HealthChecksClient(HttpClient http)
{
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    public const int MaxChecks = 1000;

    /// <summary>Statuses healthchecks.io reports; anything else reads as <c>unknown</c>.</summary>
    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal) { "new", "up", "grace", "down", "paused", "started" };

    /// <summary>
    /// The project's checks with all of <paramref name="tags"/>. Throws <see cref="HttpRequestException"/> when the API
    /// can't be reached and <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<HealthChecksAnswer> GetChecksAsync(string apiKey, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        var query = tags.Count == 0 ? string.Empty : "?" + string.Join('&', tags.Select(tag => "tag=" + Uri.EscapeDataString(tag)));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(query, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        request.Headers.Accept.ParseAdd("application/json");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new HealthChecksAnswer(answer.Status, answer.Body is null ? null : Parse(answer.Body));
    }

    /// <summary>The checks in an answer, at most <see cref="MaxChecks"/>; null when it isn't <c>{"checks": [...]}</c>.</summary>
    internal static List<HealthCheck>? Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return [.. checks.EnumerateArray().Where(check => check.ValueKind == JsonValueKind.Object).Take(MaxChecks).Select(Check)];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static HealthCheck Check(JsonElement check)
    {
        var status = Text(check, "status", 20);
        return new HealthCheck(
            Text(check, "name", 200),
            Text(check, "slug", 200),
            [.. HealthChecksSettings.SplitTags(Text(check, "tags", 1000)).Take(50)],
            Text(check, "desc", 1000),
            Statuses.Contains(status) ? status : "unknown",
            check.TryGetProperty("started", out var started) && started.ValueKind == JsonValueKind.True,
            Time(check, "last_ping"),
            Time(check, "next_ping"),
            Number(check, "n_pings"),
            Number(check, "grace"));
    }

    private static string Text(JsonElement item, string name, int max)
    {
        var text = item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
        return text.Length > max ? text[..max] : text;
    }

    private static DateTimeOffset? Time(JsonElement item, string name) =>
        DateTimeOffset.TryParse(Text(item, name, 64), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static long? Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
