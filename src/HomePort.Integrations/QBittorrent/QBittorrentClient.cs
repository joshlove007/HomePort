using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Integrations.QBittorrent;

/// <summary>What a call to qBittorrent gave back: its status and, when it was the expected JSON, the value.</summary>
public sealed record QBittorrentReply<T>(HttpStatusCode Status, T? Value)
    where T : JsonNode;

/// <summary>
/// qBittorrent's Web UI API, from its public documentation: API v2 (<c>/api/v2/auth/login</c>,
/// <c>/api/v2/torrents/info</c>, <c>/api/v2/transfer/info</c>) and, for qBittorrent before 4.1, the legacy API
/// (<c>/login</c>, <c>/query/torrents</c>, <c>/query/transferInfo</c>). Authentication is a session cookie from the
/// login call. qBittorrent refuses requests whose <c>Origin</c>/<c>Referer</c> don't match its own host, so both are
/// set to the configured URL. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class QBittorrentClient(HttpClient http)
{
    /// <summary>The longest session cookie accepted from qBittorrent (its ids are 32 characters).</summary>
    private const int MaxCookieLength = 512;

    /// <summary>
    /// Signs in and returns the session cookie as <c>name=value</c>, or null when qBittorrent gave none (wrong
    /// credentials: 200 "Fails." before 5.2, 401 since; 403 when it banned the address for too many failures). The
    /// cookie is <c>SID</c>, or <c>QBT_SID_&lt;port&gt;</c> in newer versions.
    /// </summary>
    public async Task<string?> LoginAsync(bool currentApi, string username, string password, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, currentApi ? "api/v2/auth/login" : "login", cookie: null);
        request.Content = new FormUrlEncodedContent([new("username", username), new("password", password)]);
        using var response = await http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode ? SessionCookie(response) : null;
    }

    /// <summary>The torrent list, sorted by qBittorrent. 403 means the session expired.</summary>
    public async Task<QBittorrentReply<JsonArray>> GetTorrentsAsync(bool currentApi, string cookie, string sort, bool reverse, CancellationToken cancellationToken)
    {
        var query = $"?sort={Uri.EscapeDataString(sort)}&reverse={(reverse ? "true" : "false")}";
        var (status, node) = await GetJsonAsync((currentApi ? "api/v2/torrents/info" : "query/torrents") + query, cookie, cancellationToken);
        return new QBittorrentReply<JsonArray>(status, node as JsonArray);
    }

    /// <summary>Global transfer info: <c>dl_info_speed</c>, <c>up_info_speed</c> (bytes/s), <c>connection_status</c>, ...</summary>
    public async Task<QBittorrentReply<JsonObject>> GetTransferInfoAsync(bool currentApi, string cookie, CancellationToken cancellationToken)
    {
        var (status, node) = await GetJsonAsync(currentApi ? "api/v2/transfer/info" : "query/transferInfo", cookie, cancellationToken);
        return new QBittorrentReply<JsonObject>(status, node as JsonObject);
    }

    private async Task<(HttpStatusCode Status, JsonNode? Node)> GetJsonAsync(string path, string cookie, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, path, cookie);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (response.StatusCode, null);
        }

        try
        {
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)));
        }
        catch (JsonException)
        {
            return (response.StatusCode, null);
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? cookie)
    {
        var baseUri = http.BaseAddress ?? throw new InvalidOperationException("The qBittorrent client has no base address.");
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Referrer = baseUri;
        request.Headers.TryAddWithoutValidation("Origin", baseUri.GetLeftPart(UriPartial.Authority));
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        return request;
    }

    /// <summary>The session cookie from a login response as <c>name=value</c>, or null.</summary>
    internal static string? SessionCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }

        foreach (var header in values)
        {
            var pair = header.Split(';', 2)[0].Trim();
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0 || pair.Length > MaxCookieLength)
            {
                continue;
            }

            var name = pair[..equals];
            var value = pair[(equals + 1)..];
            if ((name == "SID" || name.StartsWith("QBT_SID_", StringComparison.Ordinal)) && value.Length > 0 && value.All(IsCookieChar) && name.All(IsCookieChar))
            {
                return pair;
            }
        }

        return null;
    }

    private static bool IsCookieChar(char c) => c is > ' ' and < (char)127 and not (';' or ',' or '"' or '\\');
}
