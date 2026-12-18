using System.Globalization;
using System.Text.Json.Nodes;
using static HomePort.Integrations.UntrustedJson;

namespace HomePort.Integrations.Seerr;

/// <summary>
/// A Seerr account, as far as finding a HomePort user's account goes. <see cref="Names"/> are only the names Seerr
/// takes from the media server it signs the account in with (<c>plexUsername</c>, <c>jellyfinUsername</c>), never
/// <c>username</c>, which every account can set for itself. <see cref="UserType"/> is Seerr's: 1 Plex, 2 local,
/// 3 Jellyfin, 4 Emby. <see cref="DisplayName"/> never looks like an email address.
/// </summary>
public sealed record SeerrUser(int Id, string? Email, string DisplayName, int UserType, IReadOnlyList<string> Names)
{
    public const int PlexUser = 1;

    /// <summary>
    /// The email, when the account can't set it itself: Seerr only lets Plex accounts keep the address plex.tv gives
    /// them; local, Jellyfin and Emby accounts can change theirs to anything not yet taken.
    /// </summary>
    public string? VerifiedEmail => UserType == PlexUser ? Email : null;
}

/// <summary>One media request. <see cref="Status"/> is Seerr's request status, <see cref="MediaStatus"/> the title's availability.</summary>
public sealed record SeerrRequest(
    int Id, int Status, string MediaType, int TmdbId, int? MediaId, int MediaStatus, bool Is4k, DateTime? Created, SeerrUser? RequestedBy, IReadOnlyList<int> Seasons)
{
    public const int Pending = 1;
    public const int Approved = 2;
    public const int Declined = 3;
    public const int Failed = 4;
    public const int Completed = 5;
}

/// <summary>A page of requests and how many there are altogether.</summary>
public sealed record SeerrRequestPage(int Total, IReadOnlyList<SeerrRequest> Requests);

/// <summary>A movie or series as Seerr describes it (from TMDB), with its availability.</summary>
public sealed record SeerrTitle(string MediaType, int TmdbId, string Title, string? Year, string? Overview, string? PosterPath, int MediaStatus, IReadOnlyList<SeerrSeason> Seasons);

public sealed record SeerrSeason(int Number, string? Name, int Episodes);

/// <summary>A movie or series found by a search, with its availability in HD and in 4K.</summary>
public sealed record SeerrSearchResult(string MediaType, int TmdbId, string Title, string? Year, int MediaStatus, int MediaStatus4k);

/// <summary>Seerr's accounts; <see cref="Complete"/> says whether that's all of them.</summary>
public sealed record SeerrUserList(IReadOnlyList<SeerrUser> Users, bool Complete);

/// <summary>
/// Seerr's request management (<c>/api/v1/request</c>, <c>/media</c>, <c>/movie</c>, <c>/tv</c>, <c>/search</c>,
/// <c>/user</c>, <c>/service</c>, from Seerr's public OpenAPI description), with the API key in
/// <see cref="SeerrCaller.ApiKey"/>. Answers are read as untrusted JSON: anything unreadable is an
/// <see cref="IntegrationException"/> without a status.
/// </summary>
public sealed partial class SeerrClient
{
    /// <summary>Seerr's media availability: <c>MediaStatus</c> in its API.</summary>
    public const int MediaUnknown = 1;
    public const int MediaPending = 2;
    public const int MediaProcessing = 3;
    public const int MediaPartiallyAvailable = 4;
    public const int MediaAvailable = 5;
    public const int MediaDeleted = 6;

    public const int MaxTitle = 300;

    /// <summary>The newest requests first. <paramref name="mediaType"/> is <c>movie</c>, <c>tv</c> or <c>all</c>.</summary>
    public async Task<SeerrRequestPage> GetRequestsAsync(
        SeerrCaller caller, int take, int skip, string mediaType, int? requestedBy, CancellationToken cancellationToken)
    {
        var query = string.Create(CultureInfo.InvariantCulture, $"request?take={take}&skip={skip}&filter=all&sort=added&mediaType={mediaType}");
        if (requestedBy is { } user)
        {
            query += string.Create(CultureInfo.InvariantCulture, $"&requestedBy={user}");
        }

        var page = await GetJsonAsync(caller, query, cancellationToken);
        var requests = Objects(Get(page, "results")).Select(ParseRequest).OfType<SeerrRequest>().ToList();
        return new SeerrRequestPage(Int(Get(page, "pageInfo"), "results") ?? requests.Count, requests);
    }

    public async Task<SeerrRequest?> GetRequestAsync(SeerrCaller caller, int id, CancellationToken cancellationToken) =>
        ParseRequest(await GetJsonAsync(caller, Invariant($"request/{id}"), cancellationToken));

    /// <summary>
    /// Requests a title acting as Seerr account <paramref name="actAs"/> (<c>X-API-User</c>), so Seerr applies that
    /// account's permissions, quotas and auto-approval; null acts as the API key's own (admin) account. Seerr decides
    /// whether a request starts approved from the account making the call, so the account is never named in the body.
    /// <paramref name="seasons"/> is ignored for movies; for series an empty list means every season.
    /// </summary>
    public async Task CreateRequestAsync(
        SeerrCaller caller, string mediaType, int tmdbId, IReadOnlyList<int>? seasons, bool is4k, int? actAs, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?> { ["mediaType"] = mediaType, ["mediaId"] = tmdbId, ["is4k"] = is4k };
        if (mediaType == "tv")
        {
            body["seasons"] = seasons is { Count: > 0 } ? seasons : (object)"all";
        }

        using var response = await SendAsync(caller with { ActAsUserId = actAs }, HttpMethod.Post, "request", body, cancellationToken);
    }

    /// <summary>Approves or declines a pending request.</summary>
    public async Task SetRequestStatusAsync(SeerrCaller caller, int id, bool approve, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Post, Invariant($"request/{id}/{(approve ? "approve" : "decline")}"), new { }, cancellationToken);
    }

    public async Task DeleteRequestAsync(SeerrCaller caller, int id, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Delete, Invariant($"request/{id}"), null, cancellationToken);
    }

    /// <summary>Marks a title <c>available</c>, <c>pending</c>, <c>unknown</c>, ... (Seerr's media status names).</summary>
    public async Task SetMediaStatusAsync(SeerrCaller caller, int mediaId, string status, bool is4k, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Post, Invariant($"media/{mediaId}/{status}"), new { is4k }, cancellationToken);
    }

    /// <summary>A movie's or series' details; null when Seerr's answer has no title.</summary>
    public async Task<SeerrTitle?> GetTitleAsync(SeerrCaller caller, string mediaType, int tmdbId, CancellationToken cancellationToken)
    {
        var tv = mediaType == "tv";
        var node = await GetJsonAsync(caller, Invariant($"{(tv ? "tv" : "movie")}/{tmdbId}"), cancellationToken);
        if (Text(node, tv ? "name" : "title", MaxTitle) is not { } title)
        {
            return null;
        }

        var seasons = tv
            ? Objects(Get(node, "seasons"))
                .Select(s => Int(s, "seasonNumber") is { } number ? new SeerrSeason(number, Text(s, "name", MaxTitle), Int(s, "episodeCount") ?? 0) : null)
                .OfType<SeerrSeason>().Take(200).ToList()
            : [];
        return new SeerrTitle(tv ? "tv" : "movie", tmdbId, title, Year(Text(node, tv ? "firstAirDate" : "releaseDate", 40)),
            Text(node, "overview", 2000), Text(node, "posterPath", 200), Int(Get(node, "mediaInfo"), "status") ?? MediaUnknown, seasons);
    }

    /// <summary>Movies and series matching <paramref name="query"/> (the first page; people are left out).</summary>
    public async Task<IReadOnlyList<SeerrSearchResult>> SearchAsync(SeerrCaller caller, string query, CancellationToken cancellationToken)
    {
        var node = await GetJsonAsync(caller, "search?query=" + Uri.EscapeDataString(query) + "&page=1", cancellationToken);
        return Objects(Get(node, "results"))
            .Select(result =>
            {
                var type = Text(result, "mediaType", 10);
                var tv = type == "tv";
                var media = Get(result, "mediaInfo");
                return type is "movie" or "tv" && Int(result, "id") is { } id && Text(result, tv ? "name" : "title", MaxTitle) is { } title
                    ? new SeerrSearchResult(type, id, title, Year(Text(result, tv ? "firstAirDate" : "releaseDate", 40)),
                        Int(media, "status") ?? MediaUnknown, Int(media, "status4k") ?? MediaUnknown)
                    : null;
            })
            .OfType<SeerrSearchResult>()
            .ToList();
    }

    /// <summary>
    /// Every Seerr account, read <paramref name="pageSize"/> at a time for at most <paramref name="maxPages"/> pages.
    /// <see cref="SeerrUserList.Complete"/> is only true when the whole list was read (the count Seerr reports, every
    /// entry readable); a list cut short by the page limit, or by a server that ignores <c>skip</c>, isn't.
    /// </summary>
    public async Task<SeerrUserList> GetUsersAsync(SeerrCaller caller, int pageSize, int maxPages, CancellationToken cancellationToken)
    {
        var users = new Dictionary<int, SeerrUser>();
        for (var page = 0; page < maxPages; page++)
        {
            var node = await GetJsonAsync(caller, Invariant($"user?take={pageSize}&skip={page * pageSize}"), cancellationToken);
            var results = Objects(Get(node, "results")).ToList();
            var before = users.Count;
            foreach (var user in results.Select(ParseUser).OfType<SeerrUser>())
            {
                users.TryAdd(user.Id, user);
            }

            var total = Int(Get(node, "pageInfo"), "results");
            var readable = results.All(r => ParseUser(r) is not null);
            if (results.Count < pageSize || (total is { } count && users.Count >= count))
            {
                return new SeerrUserList([.. users.Values], readable && (total is null || users.Count >= total));
            }

            if (users.Count == before || !readable)
            {
                return new SeerrUserList([.. users.Values], false);
            }
        }

        return new SeerrUserList([.. users.Values], false);
    }

    /// <summary>Whether a 4K Radarr (movies) or Sonarr (series) server is set up.</summary>
    public async Task<bool> Has4kServerAsync(SeerrCaller caller, string mediaType, CancellationToken cancellationToken)
    {
        var node = await GetJsonAsync(caller, mediaType == "tv" ? "service/sonarr" : "service/radarr", cancellationToken);
        return Objects(node).Any(server => Bool(server, "is4k"));
    }

    private async Task<JsonNode?> GetJsonAsync(SeerrCaller caller, string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Get, path, null, cancellationToken);
        return await UntrustedJson.ReadAsync(response, App, "GET /api/v1/" + path.Split('?')[0], cancellationToken);
    }

    private static SeerrRequest? ParseRequest(JsonNode? node)
    {
        var media = Get(node, "media");
        var type = Text(node, "type", 10) ?? Text(media, "mediaType", 10);
        if (Int(node, "id") is not { } id || type is not ("movie" or "tv") || Int(media, "tmdbId") is not { } tmdbId)
        {
            return null;
        }

        var is4k = Bool(node, "is4k");
        var seasons = Objects(Get(node, "seasons")).Select(s => Int(s, "seasonNumber")).OfType<int>().Take(200).ToList();
        return new SeerrRequest(id, Int(node, "status") ?? 0, type, tmdbId, Int(media, "id"), Int(media, is4k ? "status4k" : "status") ?? MediaUnknown,
            is4k, Date(node, "createdAt"), ParseUser(Get(node, "requestedBy")), seasons);
    }

    private static SeerrUser? ParseUser(JsonNode? node)
    {
        if (Int(node, "id") is not { } id)
        {
            return null;
        }

        string[] names = [.. new[] { Text(node, "plexUsername", 200), Text(node, "jellyfinUsername", 200) }.OfType<string>()];
        var email = Text(node, "email", 320);

        // Seerr falls back to the email for an account without a username: never show anything that looks like one.
        var displayName = new[] { Text(node, "displayName", 200) }.Concat(names)
            .FirstOrDefault(name => name is not null && !name.Contains('@', StringComparison.Ordinal) && !string.Equals(name, email, StringComparison.OrdinalIgnoreCase))
            ?? UnnamedUser;
        return new SeerrUser(id, email, displayName, Int(node, "userType") ?? 0, names);
    }

    /// <summary>What an account is called when every name it has looks like an email address.</summary>
    public const string UnnamedUser = "Seerr user";

    private static string? Year(string? date) => date is { Length: >= 4 } && date[..4].All(char.IsAsciiDigit) ? date[..4] : null;

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
