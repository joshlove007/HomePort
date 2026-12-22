using System.Globalization;
using System.Net;
using System.Text.Json;

namespace HomePort.Integrations.Nextcloud;

/// <summary>What Nextcloud's server info says: its version, free space, users, files and the users active today; null where it said nothing.</summary>
public sealed record NextcloudInfo(string? Version, long? FreeBytes, long? Users, long? Files, long? ActiveToday);

/// <summary>What Nextcloud answered: the status, and the server info when it was a readable 2xx answer.</summary>
public sealed record NextcloudAnswer(HttpStatusCode Status, NextcloudInfo? Info);

/// <summary>
/// The Server info app's monitoring endpoint (Nextcloud admin manual, "Monitoring"):
/// <c>GET ocs/v2.php/apps/serverinfo/api/v1/info?format=json</c> with the token shown under Administration settings >
/// System in <c>NC-Token</c>. That token only reads this summary; it can't sign in.
/// </summary>
public sealed class NextcloudClient(HttpClient http)
{
    public const string InfoPath = "ocs/v2.php/apps/serverinfo/api/v1/info?format=json&skipApps=true&skipUpdate=true";

    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>
    /// The server info. Throws <see cref="HttpRequestException"/> when Nextcloud can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<NextcloudAnswer> GetInfoAsync(string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, InfoPath);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Add("OCS-APIRequest", "true");
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Add("NC-Token", token);
        }

        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new NextcloudAnswer(answer.Status, answer.Body is null ? null : Parse(answer.Body));
    }

    /// <summary>The info in an answer; null when it isn't <c>{"ocs": {"data": {"nextcloud": {...}}}}</c>.</summary>
    internal static NextcloudInfo? Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (Child(document.RootElement, "ocs", "data") is not { } data || Child(data, "nextcloud") is not { } nextcloud)
            {
                return null;
            }

            var system = Child(nextcloud, "system");
            var storage = Child(nextcloud, "storage");
            var active = Child(data, "activeUsers");
            var version = system is { } s && s.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return new NextcloudInfo(
                version is { Length: > 0 and <= 40 } ? version : null,
                Count(system, "freespace"), Count(storage, "num_users"), Count(storage, "num_files"), Count(active, "last24hours"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? Child(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return null;
            }
        }

        return element.ValueKind == JsonValueKind.Object ? element : null;
    }

    // Nextcloud sends some counts as numbers and some as numeric strings.
    private static long? Count(JsonElement? element, string name)
    {
        if (element is not { } parent || !parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) && number >= 0 => number,
            JsonValueKind.Number when value.TryGetDouble(out var real) && real >= 0 && real < long.MaxValue => (long)real,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var text) => text,
            _ => null,
        };
    }
}
