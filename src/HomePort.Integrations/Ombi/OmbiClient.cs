using System.Net.Http.Json;
using System.Text.Json.Nodes;
using static HomePort.Integrations.UntrustedJson;

namespace HomePort.Integrations.Ombi;

/// <summary>An Ombi account: what a HomePort user is matched by and what Ombi names them.</summary>
public sealed record OmbiUser(string UserName, string? Alias, string? Email)
{
    /// <summary>What an account is called when every name it has looks like an email address.</summary>
    public const string Unnamed = "Ombi user";

    /// <summary>
    /// The name to show (its alias first when <paramref name="alias"/>), never one that looks like an email address.
    /// Only for showing: <see cref="UserName"/> is what accounts are matched and requests are made by.
    /// </summary>
    public string DisplayName(bool alias) => alias ? DisplayNames.Safe(Unnamed, Email, Alias, UserName) : DisplayNames.Safe(Unnamed, Email, UserName);
}

/// <summary>
/// One request: a movie request, or one person's request for a series (Ombi calls those child requests, and
/// <see cref="Id"/> is the child's id). <see cref="MediaId"/> is the TMDB id of a movie, the TVDB id of a series.
/// </summary>
public sealed record OmbiRequest(
    int Id, string Type, string Title, int MediaId, bool Approved, bool Available, bool Denied, DateTime? Requested, OmbiUser? RequestedBy, string? Year);

/// <summary>A movie (TMDB id) or series (TVDB id) found by a search.</summary>
public sealed record OmbiSearchResult(string Type, int Id, string Title, string? Year, bool Requested, bool Available);

/// <summary>Whether Ombi did what it was asked; <see cref="Message"/> is Ombi's own explanation when it didn't.</summary>
public sealed record OmbiOutcome(bool Ok, string? Message);

/// <summary>
/// Ombi's request API (<c>/api/v1/Request</c>, <c>/api/v1/Search</c>, <c>/api/v1/Identity/Users</c>), from Ombi's
/// public API documentation. The API key goes in the <c>ApiKey</c> header; Ombi then treats the call as an admin's
/// unless a <c>UserName</c> header names the account to act as, which it must know. Non-success answers throw
/// <see cref="IntegrationException"/>; unreadable ones too (without a status). Make one per call with
/// <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class OmbiClient(HttpClient http)
{
    public const string App = "Ombi";

    public const int MaxTitle = 300;

    /// <summary>Every request of <paramref name="type"/> (<c>movie</c> or <c>tv</c>), series flattened to one entry per person's request.</summary>
    public async Task<IReadOnlyList<OmbiRequest>> GetRequestsAsync(string apiKey, string type, CancellationToken cancellationToken)
    {
        var node = await SendAsync(HttpMethod.Get, $"api/v1/Request/{Kind(type)}", apiKey, null, null, cancellationToken);
        if (type != "tv")
        {
            return [.. Objects(node).Select(movie => Parse(movie, movie, "movie", Int(movie, "theMovieDbId"))).OfType<OmbiRequest>()];
        }

        return [.. Objects(node).SelectMany(series => Objects(Get(series, "childRequests")).Select(child => Parse(child, series, "tv", Int(series, "tvDbId")))).OfType<OmbiRequest>()];
    }

    /// <summary>
    /// Requests a movie (TMDB id) or a series (TVDB id; <paramref name="tvScope"/> <c>first</c>, <c>last</c> or all
    /// seasons) as <paramref name="userName"/>, or as the API key (an admin) when it's null.
    /// </summary>
    public async Task<OmbiOutcome> RequestAsync(string apiKey, string? userName, string type, int id, string tvScope, CancellationToken cancellationToken)
    {
        object body = type == "tv"
            ? new { tvDbId = id, requestAll = tvScope is not ("first" or "last"), firstSeason = tvScope == "first", latestSeason = tvScope == "last" }
            : new { theMovieDbId = id };
        return Outcome(await SendAsync(HttpMethod.Post, $"api/v1/Request/{Kind(type)}", apiKey, userName, body, cancellationToken));
    }

    /// <summary><c>approve</c>, <c>deny</c>, <c>available</c> or <c>unavailable</c> for a movie request or a series' child request.</summary>
    public async Task<OmbiOutcome> SetStatusAsync(string apiKey, string type, string action, int id, CancellationToken cancellationToken)
    {
        object body = action == "deny" ? new { id, reason = string.Empty } : new { id };
        var method = action == "deny" ? HttpMethod.Put : HttpMethod.Post;
        return Outcome(await SendAsync(method, $"api/v1/Request/{Kind(type)}/{action}", apiKey, null, body, cancellationToken));
    }

    public async Task<OmbiOutcome> DeleteAsync(string apiKey, string type, int id, CancellationToken cancellationToken)
    {
        var path = type == "tv" ? $"api/v1/Request/tv/child/{id}" : $"api/v1/Request/movie/{id}";
        return Outcome(await SendAsync(HttpMethod.Delete, path, apiKey, null, null, cancellationToken));
    }

    /// <summary>
    /// The words Ombi's <c>Search/tv/...</c> routes use for lists of their own (<c>tv/popular</c>, ...): a search for one
    /// of them would get that list instead of search results.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedTvTerms = new HashSet<string>(["popular", "anticipated", "mostwatched", "trending"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Movies through <c>POST api/v1/Search/movie</c> with the text in the body, so no search can collide with Ombi's
    /// own routes. Series only have <c>GET api/v1/Search/tv/{text}</c>: a text Ombi would take for one of its lists
    /// (<see cref="ReservedTvTerms"/>) isn't sent and finds no series.
    /// </summary>
    public async Task<IReadOnlyList<OmbiSearchResult>> SearchAsync(string apiKey, string type, string query, CancellationToken cancellationToken)
    {
        var tv = type == "tv";
        if (tv && ReservedTvTerms.Contains(query.Trim()))
        {
            return [];
        }

        var node = tv
            ? await SendAsync(HttpMethod.Get, $"api/v1/Search/tv/{PathSegment(query)}", apiKey, null, null, cancellationToken)
            : await SendAsync(HttpMethod.Post, "api/v1/Search/movie", apiKey, null, new { searchTerm = query }, cancellationToken);
        return [.. Objects(node)
            .Select(result => Int(result, "id") is { } id && id > 0 && Text(result, "title", MaxTitle) is { } title
                ? new OmbiSearchResult(tv ? "tv" : "movie", id, title, Year(Text(result, tv ? "firstAired" : "releaseDate", 40)), Bool(result, "requested"), Bool(result, "available"))
                : null)
            .OfType<OmbiSearchResult>()
            .Take(40)];
    }

    public async Task<IReadOnlyList<OmbiUser>> GetUsersAsync(string apiKey, CancellationToken cancellationToken)
    {
        var node = await SendAsync(HttpMethod.Get, "api/v1/Identity/Users", apiKey, null, null, cancellationToken);
        return [.. Objects(node)
            .Select(user => Text(user, "userName", 200) is { } name ? new OmbiUser(name, Text(user, "alias", 200), Text(user, "emailAddress", 320)) : null)
            .OfType<OmbiUser>()];
    }

    private static OmbiRequest? Parse(JsonObject request, JsonObject title, string type, int? mediaId)
    {
        if (Int(request, "id") is not { } id || Text(title, "title", MaxTitle) is not { } name || mediaId is not { } media)
        {
            return null;
        }

        var user = Get(request, "requestedUser");
        var requestedBy = Text(user, "userName", 200) is { } userName ? new OmbiUser(userName, Text(user, "alias", 200), Text(user, "email", 320)) : null;
        return new OmbiRequest(id, type, name, media, Bool(request, "approved"), Bool(request, "available"), Bool(request, "denied"),
            Date(request, "requestedDate"), requestedBy, Year(Text(title, "releaseDate", 40)));
    }

    /// <summary>Ombi answers most changes with <c>{"result": bool, "isError": bool, "message", "errorMessage"}</c>; an empty 200 is a success.</summary>
    private static OmbiOutcome Outcome(JsonNode? node)
    {
        if (node is not JsonObject)
        {
            return new OmbiOutcome(true, null);
        }

        var result = Get(node, "result") as JsonValue;
        var ok = !Bool(node, "isError") && (result is null || (result.TryGetValue<bool>(out var flag) && flag));
        return new OmbiOutcome(ok, ok ? null : Text(node, "errorMessage", 200) ?? Text(node, "message", 200));
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, string apiKey, string? userName, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("ApiKey", HeaderValue(apiKey, "API key"));
        if (userName is not null)
        {
            request.Headers.TryAddWithoutValidation("UserName", HeaderValue(userName, "user name"));
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        var step = $"{method.Method} /{string.Join('/', path.Split('/').Take(4))}";
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new IntegrationException(App, step, (int)response.StatusCode);
        }

        // Writes may answer 200 with no body at all; reads never do.
        return await ReadAsync(response, App, step, cancellationToken, allowEmpty: method != HttpMethod.Get);
    }

    /// <summary>A header value as sent: printable ASCII only, so nothing can be smuggled into the request.</summary>
    private static string HeaderValue(string value, string what) =>
        value.Length > 0 && value.All(c => c is >= ' ' and < (char)127)
            ? value
            : throw new IntegrationException($"The Ombi {what} can't be sent in a header.");

    /// <summary>
    /// Search text as one path segment. <see cref="Uri.EscapeDataString"/> escapes <c>/</c> but not dots, and
    /// <see cref="Uri"/> turns an escaped dot back into a dot, so a segment of only dots would still be a path step
    /// (<c>..</c> would turn <c>Search/movie/..</c> into <c>Search/</c>). Text of nothing but dots (or nothing) isn't
    /// sent at all; anything else stays inside the one segment.
    /// </summary>
    internal static string PathSegment(string text) =>
        text.Trim().Length > 0 && !text.Trim().All(c => c == '.')
            ? Uri.EscapeDataString(text)
            : throw new IntegrationException("That search can't be sent to Ombi.");

    private static string Kind(string type) => type == "tv" ? "tv" : "movie";

    private static string? Year(string? date) => date is { Length: >= 4 } && date[..4].All(char.IsAsciiDigit) && date[..4] != "0001" ? date[..4] : null;
}
