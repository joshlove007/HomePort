namespace HomePort.Integrations.SickRage;

/// <summary>
/// The SickChill / SickRage web API, from its built-in API builder documentation: <c>GET api/&lt;api key&gt;/?cmd=...</c>.
/// <c>future</c> lists coming episodes grouped as <c>missed</c>, <c>today</c>, <c>soon</c> and <c>later</c>, each with
/// <c>airdate</c>, <c>show_name</c>, <c>season</c>, <c>episode</c>, <c>ep_name</c> and the show's <c>indexerid</c>;
/// <c>sb.ping</c> is the connection test. Answers carry <c>result</c>: <c>success</c>, or <c>denied</c> for a wrong key.
/// The key is part of the path, so a URL from here must never be logged or shown.
/// </summary>
public sealed class SickRageClient(HttpClient http)
{
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    public Task<JsonAnswer> GetFutureAsync(string apiKey, CancellationToken cancellationToken) =>
        GetAsync(apiKey, "cmd=future&sort=date&type=missed%7Ctoday%7Csoon%7Clater&paused=0", cancellationToken);

    public Task<JsonAnswer> PingAsync(string apiKey, CancellationToken cancellationToken) => GetAsync(apiKey, "cmd=sb.ping", cancellationToken);

    /// <summary>A key that can go in a path segment as it is: SickChill's are 32 hex digits.</summary>
    public static bool IsUsableKey(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && apiKey.Length <= 128 && apiKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private async Task<JsonAnswer> GetAsync(string apiKey, string query, CancellationToken cancellationToken)
    {
        if (!IsUsableKey(apiKey))
        {
            // Never sent: it couldn't be the key SickChill made.
            return new JsonAnswer(System.Net.HttpStatusCode.Unauthorized, null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/{apiKey}/?{query}", UriKind.Relative));
        request.Headers.Accept.Add(new("application/json"));
        var answer = await CappedJson.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        // A refused key is a 200 with result "denied" on some versions, a 401 on others.
        return answer.Body is { } body && body.ValueKind == System.Text.Json.JsonValueKind.Object &&
            body.TryGetProperty("result", out var result) && result.ValueKind == System.Text.Json.JsonValueKind.String && result.GetString() == "denied"
            ? new JsonAnswer(System.Net.HttpStatusCode.Unauthorized, null)
            : answer;
    }
}
