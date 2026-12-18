using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace HomePort.Tests.Requests;

/// <summary>
/// A stand-in for Ombi's API with synthetic requests and accounts. Like the real server it refuses calls without its
/// API key and fails calls that act as a <c>UserName</c> it doesn't know; changes answer Ombi's
/// <c>{"result", "isError", "errorMessage"}</c>.
/// </summary>
internal sealed class FakeOmbi : HttpMessageHandler
{
    public const string BaseUrl = "http://ombi.test:3579";

    public const string ApiKey = "synthetic-ombi-api-key";

    public const string ErrorDetail = "unreachable http://ombi.test/?apikey=leaky-detail";

    public List<string> Calls { get; } = [];

    /// <summary>Body and <c>UserName</c> header of each change, by method and path.</summary>
    public Dictionary<string, (string Body, string? UserName)> Changes { get; } = [];

    public bool Down { get; set; }

    public string? RawMovies { get; set; }

    public JsonArray Users { get; } =
    [
        new JsonObject { ["id"] = "u1", ["userName"] = "alice", ["alias"] = "Ally", ["emailAddress"] = "alice@example.test" },
        new JsonObject { ["id"] = "u2", ["userName"] = "bob", ["emailAddress"] = "bob@example.test" },
    ];

    public int ListCalls
    {
        get
        {
            lock (Calls)
            {
                return Calls.Count(c => c.StartsWith("GET /api/v1/Request/", StringComparison.Ordinal));
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var userName = request.Headers.TryGetValues("UserName", out var names) ? names.Single() : null;
        lock (Calls)
        {
            Calls.Add($"{request.Method} {path}");
        }

        if (request.Method != HttpMethod.Get)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Calls)
            {
                Changes[$"{request.Method} {path}"] = (body, userName);
            }
        }

        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }

        if (!request.Headers.TryGetValues("ApiKey", out var keys) || keys.Single() != ApiKey ||
            (userName is not null && !Users.Any(u => (string?)u!["userName"] == userName)))
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[2..];
        return (request.Method.Method, segments) switch
        {
            ("GET", ["Request", "movie"]) => Json(RawMovies ?? Movies()),
            ("GET", ["Request", "tv"]) => Json(Series()),
            ("POST", ["Request", "movie" or "tv"]) => Changes[$"POST {path}"].Body.Contains("999", StringComparison.Ordinal)
                ? Json("""{"result":false,"isError":true,"errorMessage":"This has already been requested"}""")
                : Json("""{"result":true,"isError":false,"requestId":50}"""),
            (_, ["Request", "movie" or "tv", "approve" or "deny" or "available" or "unavailable"]) =>
                Changes[$"{request.Method} {path}"].Body.Contains("\"id\":77", StringComparison.Ordinal)
                    ? Json("""{"result":false,"isError":true,"errorMessage":"Request does not exist"}""")
                    : Json("""{"result":true,"isError":false}"""),
            ("DELETE", ["Request", "movie", _] or ["Request", "tv", "child", _]) => new HttpResponseMessage(HttpStatusCode.OK),
            // Like Ombi, its own lists answer before the search route: a search for "popular" would get the list.
            ("GET", ["Search", "movie", "popular" or "nowplaying" or "toprated" or "upcoming"]) => Json(Discovery),
            ("GET", ["Search", "tv", var term]) when term.ToLowerInvariant() is "popular" or "anticipated" or "mostwatched" or "trending" => Json(Discovery),
            ("POST", ["Search", "movie"]) => Json("""[{"id":100,"title":"Ombi Movie","releaseDate":"2021-01-01T00:00:00","requested":true},{"id":400,"title":"Fresh Ombi Movie","releaseDate":"2024-01-01T00:00:00"}]"""),
            ("GET", ["Search", "tv", _]) => Json("""[{"id":300,"title":"Ombi Series","firstAired":"2019-01-01","available":true}]"""),
            ("GET", ["Identity", "Users"]) => Json(Users.ToJsonString()),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private const string Discovery = """[{"id":999,"title":"Discovery List","releaseDate":"2020-01-01T00:00:00"}]""";

    private static string Movies() => """
        [
          {"id":21,"title":"Ombi Movie","theMovieDbId":100,"approved":false,"available":false,"denied":false,"requestedDate":"2026-12-02T10:00:00",
           "releaseDate":"2021-01-01T00:00:00","requestedUser":{"userName":"alice","alias":"Ally","email":"alice@example.test"}},
          {"id":22,"title":"Old Ombi Movie","theMovieDbId":101,"approved":true,"available":true,"denied":false,"requestedDate":"2026-09-02T10:00:00",
           "releaseDate":"2001-01-01T00:00:00","requestedUser":{"userName":"bob","email":"bob@example.test"}}
        ]
        """;

    private static string Series() => """
        [
          {"id":5,"title":"Ombi Series","tvDbId":300,"releaseDate":"2019-01-01T00:00:00","childRequests":[
            {"id":31,"approved":false,"available":false,"denied":true,"requestedDate":"2026-11-02T10:00:00","requestedUser":{"userName":"alice","alias":"Ally","email":"alice@example.test"}},
            {"id":32,"approved":true,"available":false,"denied":false,"requestedDate":"2026-12-05T10:00:00","requestedUser":{"userName":"bob","email":"bob@example.test"}}]}
        ]
        """;

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
