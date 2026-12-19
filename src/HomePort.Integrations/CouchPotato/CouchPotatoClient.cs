namespace HomePort.Integrations.CouchPotato;

/// <summary>
/// CouchPotato's API, from the API documentation it serves at <c>/docs</c>: every call is
/// <c>GET api/&lt;api key&gt;/&lt;command&gt;</c>. <c>media.list</c> with <c>type=movie</c> and <c>status=active</c>
/// lists the wanted movies with their <c>info.release_date</c> (<c>theater</c> and <c>dvd</c> as Unix times) and
/// <c>releases</c>; <c>app.available</c> answers <c>{"success": true}</c> and is the connection test. The key is part of
/// the path, so a URL from here must never be logged or shown; make one client per call with
/// <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class CouchPotatoClient(HttpClient http)
{
    /// <summary>The wanted list with each movie's info; a large one is a few MB.</summary>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    public Task<JsonAnswer> GetWantedAsync(string apiKey, CancellationToken cancellationToken) =>
        GetAsync(apiKey, "media.list?type=movie&status=active", cancellationToken);

    public Task<JsonAnswer> GetAvailableAsync(string apiKey, CancellationToken cancellationToken) =>
        GetAsync(apiKey, "app.available", cancellationToken);

    /// <summary>A key that can go in a path segment as it is: CouchPotato's are 32 hex digits.</summary>
    public static bool IsUsableKey(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && apiKey.Length <= 128 && apiKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private async Task<JsonAnswer> GetAsync(string apiKey, string command, CancellationToken cancellationToken)
    {
        if (!IsUsableKey(apiKey))
        {
            // Never sent: it couldn't be the key CouchPotato made.
            return new JsonAnswer(System.Net.HttpStatusCode.Unauthorized, null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/{apiKey}/{command}", UriKind.Relative));
        request.Headers.Accept.Add(new("application/json"));
        var answer = await CappedJson.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        // A key CouchPotato doesn't know gets an answer that says it didn't work rather than an error status.
        return answer.Body is { ValueKind: System.Text.Json.JsonValueKind.Object } body &&
            body.TryGetProperty("success", out var success) && success.ValueKind == System.Text.Json.JsonValueKind.False
            ? new JsonAnswer(System.Net.HttpStatusCode.Unauthorized, null)
            : answer;
    }
}
