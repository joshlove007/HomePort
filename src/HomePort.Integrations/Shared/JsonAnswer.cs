using System.Net;
using System.Text.Json;

namespace HomePort.Integrations;

/// <summary>What an app answered: its status and, for a 2xx JSON answer that fit the size limit and could be read, the body.</summary>
public sealed record JsonAnswer(HttpStatusCode Status, JsonElement? Body)
{
    /// <summary>401 or 403: the app refused the credentials.</summary>
    public bool IsRejected => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}

/// <summary>
/// <see cref="CappedResponse.SendAsync"/> for JSON APIs: a body that is too big, cut off, undecodable or not JSON is no
/// body. Not reaching the app throws <see cref="HttpRequestException"/>; running out of time throws
/// <see cref="OperationCanceledException"/>.
/// </summary>
public static class CappedJson
{
    public static async Task<JsonAnswer> SendAsync(HttpClient http, HttpRequestMessage request, int maxBytes, CancellationToken cancellationToken)
    {
        var answer = await CappedResponse.SendAsync(http, request, maxBytes, cancellationToken);
        if (answer.Body is null)
        {
            return new JsonAnswer(answer.Status, null);
        }

        try
        {
            using var document = JsonDocument.Parse(answer.Body);
            return new JsonAnswer(answer.Status, document.RootElement.Clone());
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return new JsonAnswer(answer.Status, null);
        }
    }
}
