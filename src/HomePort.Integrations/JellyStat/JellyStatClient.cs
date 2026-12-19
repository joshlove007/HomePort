using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HomePort.Integrations.JellyStat;

/// <summary>
/// JellyStat's API, from the Swagger document it publishes (<c>backend/swagger.json</c>), authenticated with an API key
/// made under its settings, sent as the <c>x-api-token</c> header (never in the URL). Used here:
/// <c>GET stats/getLibraryOverview</c> (each library's item counts), <c>POST stats/getMostActiveUsers</c> and
/// <c>POST stats/getMostViewedByType</c> (<c>{"days": n, "type": "Movie"|"Series"|"Audio"}</c>, the top five),
/// <c>GET api/getHistory?size=&amp;page=</c> (the latest plays) and <c>POST api/getItemDetails</c> (<c>{"Id": ...}</c>).
/// A refused key is 401 or 403.
/// </summary>
public sealed class JellyStatClient(HttpClient http)
{
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    public static readonly IReadOnlyList<string> ViewTypes = ["Movie", "Series", "Audio"];

    public Task<JsonAnswer> GetLibraryOverviewAsync(string apiKey, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, "stats/getLibraryOverview", null, apiKey, cancellationToken);

    public Task<JsonAnswer> GetMostActiveUsersAsync(string apiKey, int days, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "stats/getMostActiveUsers", new Dictionary<string, object> { ["days"] = days }, apiKey, cancellationToken);

    public Task<JsonAnswer> GetMostViewedAsync(string apiKey, int days, string type, CancellationToken cancellationToken) =>
        ViewTypes.Contains(type)
            ? SendAsync(HttpMethod.Post, "stats/getMostViewedByType", new Dictionary<string, object> { ["days"] = days, ["type"] = type }, apiKey, cancellationToken)
            : throw new ArgumentOutOfRangeException(nameof(type));

    public Task<JsonAnswer> GetHistoryAsync(string apiKey, int size, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, $"api/getHistory?size={size.ToString(CultureInfo.InvariantCulture)}&page=1", null, apiKey, cancellationToken);

    public Task<JsonAnswer> GetItemDetailsAsync(string apiKey, string itemId, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, "api/getItemDetails", new Dictionary<string, object> { ["Id"] = itemId }, apiKey, cancellationToken);

    /// <summary>An API key that can go in a header: printable ASCII, no spaces.</summary>
    public static bool IsUsableKey(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && apiKey.Length <= 512 && apiKey.All(c => c is > ' ' and < (char)127);

    private async Task<JsonAnswer> SendAsync(HttpMethod method, string path, Dictionary<string, object>? body, string apiKey, CancellationToken cancellationToken)
    {
        if (!IsUsableKey(apiKey))
        {
            return new JsonAnswer(System.Net.HttpStatusCode.Unauthorized, null);
        }

        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("x-api-token", apiKey);
        if (body is not null)
        {
            // A plain body with its length: some servers and proxies refuse chunked requests.
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return await CappedJson.SendAsync(http, request, MaxResponseBytes, cancellationToken);
    }
}
