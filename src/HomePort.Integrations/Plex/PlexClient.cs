using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.Plex;

/// <summary>
/// Plex Media Server's HTTP API (JSON with <c>Accept: application/json</c>). The token goes in the
/// <c>X-Plex-Token</c> header, never in a URL, so it can't end up in a log line or an exception message. A non-2xx
/// answer throws <see cref="HttpRequestException"/> with its <see cref="HttpRequestException.StatusCode"/> set; an
/// answer that can't be read (broken compression, invalid JSON, too big) throws one without a status.
/// </summary>
public sealed partial class PlexClient(HttpClient http)
{
    /// <summary>Largest image passed on; the homepage image proxy has the same limit.</summary>
    public const int MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>Hub types for recently added: movies, TV, music.</summary>
    public const int MovieType = 1;

    public const int ShowType = 2;

    public const int ArtistType = 8;

    /// <summary>What's playing now (<c>/status/sessions</c>).</summary>
    public Task<IReadOnlyList<PlexMetadata>> GetSessionsAsync(string token, CancellationToken cancellationToken) =>
        GetMetadataListAsync("status/sessions", token, cancellationToken);

    /// <summary>The newest items of one type (<see cref="MovieType"/>, <see cref="ShowType"/>, <see cref="ArtistType"/>).</summary>
    public Task<IReadOnlyList<PlexMetadata>> GetRecentlyAddedAsync(string token, int type, int limit, CancellationToken cancellationToken) =>
        GetMetadataListAsync(
            string.Create(CultureInfo.InvariantCulture, $"hubs/home/recentlyAdded?type={type}&X-Plex-Container-Start=0&X-Plex-Container-Size={limit}"),
            token, cancellationToken);

    /// <summary>The video playlists.</summary>
    public Task<IReadOnlyList<PlexMetadata>> GetPlaylistsAsync(string token, CancellationToken cancellationToken) =>
        GetMetadataListAsync("playlists?playlistType=video", token, cancellationToken);

    /// <summary>
    /// The library items matching <paramref name="query"/> (<c>/search?query=</c>), at most <paramref name="limit"/>. The
    /// query only ever travels escaped in the query string.
    /// </summary>
    public Task<IReadOnlyList<PlexMetadata>> SearchAsync(string token, string query, int limit, CancellationToken cancellationToken) =>
        GetMetadataListAsync(
            string.Create(CultureInfo.InvariantCulture, $"search?query={Uri.EscapeDataString(query)}&X-Plex-Container-Start=0&X-Plex-Container-Size={limit}"),
            token, cancellationToken);

    /// <summary>A playlist's first items, by the <c>key</c> Plex gave the playlist (<c>/playlists/&lt;id&gt;/items</c>).</summary>
    public Task<IReadOnlyList<PlexMetadata>> GetPlaylistItemsAsync(string token, string playlistKey, int limit, CancellationToken cancellationToken)
    {
        if (!PlaylistItemsPath().IsMatch(playlistKey))
        {
            return Task.FromResult<IReadOnlyList<PlexMetadata>>([]);
        }

        return GetMetadataListAsync(
            string.Create(CultureInfo.InvariantCulture, $"{playlistKey[1..]}?X-Plex-Container-Start=0&X-Plex-Container-Size={limit}"), token, cancellationToken);
    }

    /// <summary>One item's details by its rating key (digits only), or null when Plex has none.</summary>
    public async Task<PlexMetadata?> GetMetadataAsync(string token, string ratingKey, CancellationToken cancellationToken)
    {
        if (!IsRatingKey(ratingKey))
        {
            return null;
        }

        var items = await GetMetadataListAsync($"library/metadata/{ratingKey}", token, cancellationToken);
        return items.Count > 0 ? items[0] : null;
    }

    /// <summary>The libraries (<c>/library/sections</c>); also how a token is tested, since it needs one.</summary>
    public Task<IReadOnlyList<PlexLibrarySection>> GetSectionsAsync(string token, CancellationToken cancellationToken) =>
        GetJsonAsync<IReadOnlyList<PlexLibrarySection>>("library/sections", token, container => [.. PlexJson.Objects(container, "Directory")
            .Select(directory => (Id: PlexJson.Text(directory, "key"), Title: PlexJson.Text(directory, "title"), Type: PlexJson.Text(directory, "type")))
            .Where(section => !string.IsNullOrEmpty(section.Id))
            .Select(section => new PlexLibrarySection(section.Id!, section.Title ?? section.Id!, section.Type ?? string.Empty))], cancellationToken);

    /// <summary>The server's machine identifier (<c>/identity</c>), which Plex web links name the server by.</summary>
    public Task<string?> GetMachineIdAsync(string token, CancellationToken cancellationToken) =>
        GetJsonAsync("identity", token, container => PlexJson.Text(container, "machineIdentifier"), cancellationToken);

    /// <summary>
    /// Artwork at a size, through Plex's photo transcoder. <paramref name="path"/> must be a path on this server (see
    /// <see cref="IsImagePath"/>); null when it isn't, or when the image is bigger than <see cref="MaxImageBytes"/>.
    /// </summary>
    public async Task<byte[]?> GetPhotoAsync(string token, string path, int width, int height, CancellationToken cancellationToken)
    {
        if (!IsImagePath(path))
        {
            return null;
        }

        var uri = string.Create(CultureInfo.InvariantCulture,
            $"photo/:/transcode?width={width}&height={height}&minSize=1&upscale=1&url={Uri.EscapeDataString(path)}");
        return await SendAsync(uri, token, "image/*", (content, cancel) => ReadBoundedAsync(content, MaxImageBytes, cancel), cancellationToken);
    }

    /// <summary>
    /// True for the artwork paths Plex hands out for its own items (<c>/library/metadata/123/thumb/1700000000</c>, a
    /// playlist's <c>/playlists/45/composite/1700000000</c>), and nothing else: no other hosts, no query, no <c>..</c>.
    /// </summary>
    public static bool IsImagePath(string? path) => path is not null && ImagePath().IsMatch(path);

    /// <summary>
    /// Whose artwork an <see cref="IsImagePath"/> path is: the item's rating key (<c>/library/metadata/&lt;id&gt;/...</c>)
    /// or the playlist's (<c>/playlists/&lt;id&gt;/composite...</c>); both null for anything else.
    /// </summary>
    public static (string? ItemId, string? PlaylistId) ImageOwner(string? path) =>
        path is not null && ImagePath().Match(path) is { Success: true } match
            ? (match.Groups["item"].Success ? match.Groups["item"].Value : null, match.Groups["playlist"].Success ? match.Groups["playlist"].Value : null)
            : (null, null);

    public static bool IsRatingKey(string? key) => key is not null && RatingKey().IsMatch(key);

    private Task<IReadOnlyList<PlexMetadata>> GetMetadataListAsync(string uri, string token, CancellationToken cancellationToken) =>
        GetJsonAsync<IReadOnlyList<PlexMetadata>>(uri, token, container => [.. PlexJson.Objects(container, "Metadata").Select(PlexMetadata.Parse)], cancellationToken);

    /// <summary>Reads a JSON answer's <c>MediaContainer</c> with <paramref name="read"/> while the document is open.</summary>
    private Task<T> GetJsonAsync<T>(string uri, string token, Func<JsonElement, T> read, CancellationToken cancellationToken) =>
        SendAsync(uri, token, "application/json", async (content, cancel) =>
        {
            var bytes = await ReadBoundedAsync(content, IntegrationHttp.MaxResponseBytes, cancel) ?? throw Unreadable();
            using var document = JsonDocument.Parse(bytes);
            // Every Plex answer is a MediaContainer object; anything else isn't "no data", it's not Plex.
            return read(PlexJson.Object(document.RootElement, "MediaContainer") ?? throw Unreadable());
        }, cancellationToken);

    /// <summary>
    /// Sends a GET and reads the answer with <paramref name="read"/>. Whatever goes wrong while reading (a broken
    /// compressed body, invalid JSON, a cut connection) becomes an <see cref="HttpRequestException"/>, so callers treat
    /// it like an unreachable server. <see cref="HttpClient.Timeout"/> only covers the headers once they're streamed,
    /// so the whole exchange (headers and body) gets the client's timeout here; running out of it is a transport
    /// failure too. Only the caller's own cancellation passes through as it is.
    /// </summary>
    private async Task<T> SendAsync<T>(string uri, string token, string accept, Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using var request = Request(uri, token, accept);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (http.Timeout != Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(http.Timeout);
        }

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            EnsureSuccess(response);
            return await read(response.Content, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Plex didn't answer in time.");
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            throw Unreadable();
        }
    }

    /// <summary>The body, or null when it's longer than <paramref name="maxBytes"/> (checked while reading, whatever Content-Length says).</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length > maxBytes - read)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static HttpRequestMessage Request(string uri, string token, string accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, UriKind.Relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
        request.Headers.TryAddWithoutValidation("X-Plex-Product", IntegrationHttp.UserAgentProduct);
        return request;
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Plex answered {(int)response.StatusCode}.", null, response.StatusCode == 0 ? HttpStatusCode.BadGateway : response.StatusCode);
        }
    }

    // No URL and no inner exception: callers log the type only.
    private static HttpRequestException Unreadable() => new("Plex sent an answer that couldn't be read.");

    [GeneratedRegex(@"^/(library/metadata/(?<item>[0-9]{1,12})/(thumb|art|banner|clearLogo)(/[0-9]{1,12})?|playlists/(?<playlist>[0-9]{1,12})/composite(/[0-9]{1,12})?)\z")]
    private static partial Regex ImagePath();

    [GeneratedRegex(@"^/playlists/[0-9]{1,12}/items\z")]
    private static partial Regex PlaylistItemsPath();

    [GeneratedRegex(@"^[0-9]{1,12}\z")]
    private static partial Regex RatingKey();
}
