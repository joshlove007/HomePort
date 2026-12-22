using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Integrations.Jellyfin;

namespace HomePort.Integrations.MediaServer;

/// <summary>
/// The parts of the Jellyfin and Emby REST APIs the homepage uses (from their public API docs): sessions, users, the
/// newest items of a user's libraries, one item's details, which libraries a user can open and which library an item is in, and artwork. Jellyfin gets its
/// <c>Authorization: MediaBrowser ... Token="..."</c> header, Emby its <c>X-Emby-Token</c> header; the key never goes
/// in a URL. Jellyfin 10.9 moved the per-user routes (<c>/Users/&lt;id&gt;/Items/...</c>) to <c>/Items/...?userId=</c>,
/// so those are tried first and the old ones on a 404 or a 405 (10.8 only has DELETE on <c>/Items/&lt;id&gt;</c>). A non-2xx answer throws <see cref="HttpRequestException"/> with
/// its status; an answer that can't be read (broken compression, bad JSON, too big, too slow) throws one without.
/// </summary>
public sealed partial class MediaServerClient(HttpClient http)
{
    public const int MaxJsonBytes = 8 * 1024 * 1024;

    /// <summary>Largest image passed on; the homepage image proxy has the same limit.</summary>
    public const int MaxImageBytes = 10 * 1024 * 1024;


    /// <summary>The device Jellyfin lists the homepage's calls under.</summary>
    public const string DeviceId = "HomePort-Homepage";

    private const string ListFields = "DateCreated,Overview";

    /// <summary>Emby leaves the year out of list answers unless asked for it; Jellyfin always sends it.</summary>
    private const string EmbyListFields = "DateCreated,Overview,ProductionYear";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<MediaServerSystemInfo> GetSystemInfoAsync(MediaServerAuth auth, CancellationToken cancellationToken) =>
        GetJsonAsync<MediaServerSystemInfo>(auth, "System/Info", cancellationToken);

    public async Task<IReadOnlyList<MediaServerUser>> GetUsersAsync(MediaServerAuth auth, CancellationToken cancellationToken) =>
        await GetJsonAsync<List<MediaServerUser>>(auth, "Users", cancellationToken);

    public async Task<IReadOnlyList<MediaServerSession>> GetSessionsAsync(MediaServerAuth auth, CancellationToken cancellationToken) =>
        await GetJsonAsync<List<MediaServerSession>>(auth, "Sessions", cancellationToken);

    /// <summary>
    /// The newest items of one type (<c>Movie</c>, <c>Episode</c>, <c>MusicAlbum</c>) in <paramref name="userId"/>'s
    /// libraries; episodes may come grouped as their show or season, tracks as their album. Only items of that type are
    /// kept: Emby 4.x ignores <c>IncludeItemTypes=MusicAlbum</c> on this route (it answers with the newest items of every
    /// type), so albums are asked for as <c>Audio</c>, which it groups into albums, and it can answer an <c>Episode</c>
    /// query with films for an account that has no shows.
    /// </summary>
    public async Task<IReadOnlyList<MediaServerItem>> GetLatestAsync(MediaServerAuth auth, string userId, string itemType, int limit, CancellationToken cancellationToken)
    {
        RequireId(userId);
        var emby = auth.Kind == MediaServerKind.Emby;
        var asked = emby && itemType == "MusicAlbum" ? "Audio" : itemType;
        var query = string.Create(CultureInfo.InvariantCulture, $"Limit={limit}&IncludeItemTypes={Uri.EscapeDataString(asked)}&Fields={(emby ? EmbyListFields : ListFields)}");
        var items = await PerUserAsync(
            auth,
            () => GetJsonAsync<List<MediaServerItem>>(auth, $"Items/Latest?userId={userId}&{query}", cancellationToken),
            () => GetJsonAsync<List<MediaServerItem>>(auth, $"Users/{userId}/Items/Latest?{query}", cancellationToken));
        return [.. items.Where(item => item is not null && IsLatestOf(itemType, item.Type))];
    }

    /// <summary>Whether an item of <paramref name="type"/> belongs in the newest items of <paramref name="asked"/>, grouped ones included.</summary>
    private static bool IsLatestOf(string asked, string? type) => asked switch
    {
        "Episode" => type is "Episode" or "Season" or "Series",
        "MusicAlbum" => type is "MusicAlbum" or "Audio",
        _ => type == asked,
    };

    /// <summary>One item as <paramref name="userId"/> sees it, or null when the user can't see it (or it doesn't exist).</summary>
    public async Task<MediaServerItem?> GetItemAsync(MediaServerAuth auth, string userId, string itemId, CancellationToken cancellationToken)
    {
        RequireId(userId);
        if (!IsItemId(itemId))
        {
            return null;
        }

        try
        {
            return await PerUserAsync(
                auth,
                () => GetJsonAsync<MediaServerItem>(auth, $"Items/{itemId}?userId={userId}", cancellationToken),
                () => GetJsonAsync<MediaServerItem>(auth, $"Users/{userId}/Items/{itemId}", cancellationToken));
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            return null;
        }
    }

    /// <summary>
    /// The libraries <paramref name="userId"/> can open (their views: <c>/UserViews</c>, before Jellyfin 10.9 and on Emby
    /// <c>/Users/&lt;id&gt;/Views</c>), as <see cref="SameItem"/> ids.
    /// </summary>
    public async Task<IReadOnlySet<string>> GetViewIdsAsync(MediaServerAuth auth, string userId, CancellationToken cancellationToken)
    {
        RequireId(userId);
        var result = await PerUserAsync(
            auth,
            () => GetJsonAsync<ItemsResult>(auth, $"UserViews?userId={userId}", cancellationToken),
            () => GetJsonAsync<ItemsResult>(auth, $"Users/{userId}/Views", cancellationToken));
        return Ids(result.Items);
    }

    /// <summary>
    /// The libraries <paramref name="userId"/> can open that Jellyfin may group into one view (movies, shows), as
    /// <see cref="SameItem"/> ids: their grouping options (<c>/UserViews/GroupingOptions</c>, before Jellyfin 10.9 and on
    /// Emby <c>/Users/&lt;id&gt;/GroupingOptions</c>). A grouped view has an id of its own, while an item's ancestors name
    /// the library itself, so the views alone miss these. Empty when the server doesn't have the route (404).
    /// </summary>
    public async Task<IReadOnlySet<string>> GetGroupableLibraryIdsAsync(MediaServerAuth auth, string userId, CancellationToken cancellationToken)
    {
        RequireId(userId);
        try
        {
            return Ids(await PerUserAsync(
                auth,
                () => GetJsonAsync<List<MediaServerItem>>(auth, $"UserViews/GroupingOptions?userId={userId}", cancellationToken),
                () => GetJsonAsync<List<MediaServerItem>>(auth, $"Users/{userId}/GroupingOptions", cancellationToken)));
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Which of <paramref name="itemIds"/> <paramref name="userId"/> finds in library <paramref name="libraryId"/>, as
    /// <see cref="SameItem"/> ids: a query as the user rooted in the library (<c>ParentId</c>, <c>Recursive</c>), so the
    /// server applies the user's parental rating and blocked tags, which Jellyfin 10.8's ancestors and per-user item
    /// routes don't. <paramref name="itemTypes"/> (comma separated) limits it to those types: Emby leaves its music albums
    /// out of a recursive query unless they're asked for by type. Null when the server answered with an error.
    /// </summary>
    public async Task<IReadOnlySet<string>?> GetItemsInLibraryAsync(
        MediaServerAuth auth, string userId, string libraryId, IReadOnlyCollection<string> itemIds, string? itemTypes, CancellationToken cancellationToken)
    {
        RequireId(userId);
        var ids = itemIds.Where(IsItemId).ToList();
        if (!IsItemId(libraryId) || ids.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var query = $"ParentId={libraryId}&Recursive=true&Ids={string.Join(',', ids)}&EnableTotalRecordCount=false&EnableImages=false&EnableUserData=false";
        if (!string.IsNullOrEmpty(itemTypes))
        {
            query += $"&IncludeItemTypes={Uri.EscapeDataString(itemTypes)}";
        }
        try
        {
            var result = await PerUserAsync(
                auth,
                () => GetJsonAsync<ItemsResult>(auth, $"Items?userId={userId}&{query}", cancellationToken),
                () => GetJsonAsync<ItemsResult>(auth, $"Users/{userId}/Items?{query}", cancellationToken));
            return Ids(result.Items);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is not null)
        {
            return null;
        }
    }

    private static HashSet<string> Ids(IEnumerable<MediaServerItem?>? items) =>
        (items ?? []).OfType<MediaServerItem>().Select(item => item.Id).Where(IsItemId).Select(id => SameItem(id!)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The ids of the folders above <paramref name="itemId"/> as <paramref name="userId"/> sees them
    /// (<c>/Items/&lt;id&gt;/Ancestors?userId=</c>): its library is among them only when the user can open it. Empty
    /// when the server doesn't know the item (404, 400); null when it answered with another error, which Jellyfin 10.8
    /// does (500) for an item in a library the user can't open. Unlike a <c>Ids=</c> query, which Jellyfin answers
    /// without checking the user's libraries, this tells which library an item is in.
    /// </summary>
    public async Task<IReadOnlyList<string>?> GetAncestorIdsAsync(MediaServerAuth auth, string userId, string itemId, CancellationToken cancellationToken)
    {
        RequireId(userId);
        if (!IsItemId(itemId))
        {
            return [];
        }

        try
        {
            var ancestors = await GetJsonAsync<List<MediaServerItem>>(auth, $"Items/{itemId}/Ancestors?userId={userId}", cancellationToken);
            return [.. ancestors.OfType<MediaServerItem>().Select(item => item.Id).OfType<string>()];
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            return [];
        }
        catch (HttpRequestException exception) when (exception.StatusCode is not null)
        {
            return null;
        }
    }

    /// <summary>An id in the form two spellings of the same item share: a GUID as dashless lower case, anything else as it is.</summary>
    public static string SameItem(string id) => Guid.TryParse(id, out var guid) ? guid.ToString("N", CultureInfo.InvariantCulture) : id;

    /// <summary>An item's artwork of <paramref name="imageType"/> at most this big, or null when it has none or it's too large.</summary>
    public async Task<byte[]?> GetImageAsync(MediaServerAuth auth, string itemId, string imageType, int width, int height, CancellationToken cancellationToken)
    {
        if (!IsItemId(itemId) || !ImageType().IsMatch(imageType))
        {
            return null;
        }

        var path = string.Create(CultureInfo.InvariantCulture, $"Items/{itemId}/Images/{imageType}?maxWidth={width}&maxHeight={height}&quality=90");
        try
        {
            return await SendAsync(auth, path, "image/*", (content, cancel) => ReadBoundedAsync(content, MaxImageBytes, cancel), cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// True for an id as these servers hand them out: a GUID for Jellyfin (with or without dashes), letters and digits
    /// for Emby. Nothing that could change a path or a query.
    /// </summary>
    public static bool IsItemId(string? id) => id is not null && ItemId().IsMatch(id);

    private static void RequireId(string userId)
    {
        if (!IsItemId(userId))
        {
            throw new HttpRequestException("The media server sent a user id HomePort can't use.");
        }
    }

    /// <summary>Jellyfin's current route, then its pre-10.9 one if that's missing (404) or only takes other methods (405); Emby only has the old one.</summary>
    private static async Task<T> PerUserAsync<T>(MediaServerAuth auth, Func<Task<T>> current, Func<Task<T>> legacy)
    {
        if (auth.Kind == MediaServerKind.Emby)
        {
            return await legacy();
        }

        try
        {
            return await current();
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return await legacy();
        }
    }

    private Task<T> GetJsonAsync<T>(MediaServerAuth auth, string path, CancellationToken cancellationToken) =>
        SendAsync(auth, path, "application/json", async (content, cancel) =>
        {
            var bytes = await ReadBoundedAsync(content, MaxJsonBytes, cancel) ?? throw Unreadable();
            return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw Unreadable();
        }, cancellationToken);

    /// <summary>
    /// Sends a GET and reads the answer with <paramref name="read"/> within the client's timeout for the whole exchange
    /// (<see cref="HttpClient.Timeout"/> stops at the headers once the body is streamed). Anything that goes wrong while
    /// reading becomes an <see cref="HttpRequestException"/>; only the caller's own cancellation passes through.
    /// </summary>
    private async Task<T> SendAsync<T>(MediaServerAuth auth, string path, string accept, Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (http.Timeout != Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(http.Timeout);
        }

        try
        {
            using var request = Request(auth, path, accept);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"The media server answered {(int)response.StatusCode}.", null, response.StatusCode == 0 ? HttpStatusCode.BadGateway : response.StatusCode);
            }

            return await read(response.Content, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The media server didn't answer in time.");
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HttpRequestException))
        {
            throw Unreadable();
        }
    }

    private static HttpRequestMessage Request(MediaServerAuth auth, string path, string accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (auth.Kind == MediaServerKind.Jellyfin)
        {
            // Jellyfin 10.11 ignores the legacy X-Emby-* headers by default.
            request.Headers.TryAddWithoutValidation("Authorization", JellyfinClient.AuthorizationHeader(DeviceId, auth.ApiKey));
        }
        else
        {
            request.Headers.TryAddWithoutValidation("X-Emby-Token", auth.ApiKey);
        }

        return request;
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

    // No URL and no inner exception: callers log the type only.
    private static HttpRequestException Unreadable() => new("The media server sent an answer that couldn't be read.");

    private sealed record ItemsResult(IReadOnlyList<MediaServerItem>? Items);

    [GeneratedRegex("^([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9A-Za-z]{1,64})\\z")]
    private static partial Regex ItemId();

    [GeneratedRegex("^(Primary|Backdrop|Thumb|Logo|Banner)\\z")]
    private static partial Regex ImageType();
}
