using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace HomePort.Tests.Requests;

/// <summary>
/// A stand-in for Seerr's API with synthetic requests, titles and accounts. Like the real server it refuses calls
/// without its API key, filters by <c>requestedBy</c> and <c>mediaType</c> (unless <see cref="IgnoreRequestedBy"/> plays an older version), pages accounts
/// and names titles only through <c>/movie</c> and <c>/tv</c>.
/// </summary>
internal sealed class FakeSeerr : HttpMessageHandler
{
    public const string BaseUrl = "http://seerr.test:5055";

    public const string ApiKey = "synthetic-seerr-api-key";

    /// <summary>Text in the exception thrown when <see cref="Down"/>; it must never reach a log or a response.</summary>
    public const string ErrorDetail = "unreachable http://seerr.test/?apikey=leaky-detail";

    public List<string> Calls { get; } = [];

    public Dictionary<string, string> Bodies { get; } = [];

    public const int Plex = 1;
    public const int Local = 2;
    public const int Jellyfin = 3;

    /// <summary>Seerr's first account, the one an API-key call acts as without <c>X-API-User</c>; only it auto-approves here.</summary>
    public const int AdminId = 1;

    /// <summary>Each request made: the account the call acted as and the status Seerr gave it (1 pending, 2 approved).</summary>
    public List<(int ActingUser, int Status)> Created { get; } = [];

    /// <summary>The calls (method and path) that carried <c>X-API-User</c>.</summary>
    public List<string> ActedAs { get; } = [];

    public bool Down { get; set; }

    public bool Stall { get; set; }

    private int _stallsCancelled;

    /// <summary>Stalled calls (<see cref="Stall"/>) that HomePort gave up on.</summary>
    public int StallsCancelled => Volatile.Read(ref _stallsCancelled);

    /// <summary>Only the title lookups (<c>/movie</c>, <c>/tv</c>) never answer.</summary>
    public bool StallTitles { get; set; }

    /// <summary>Released once for each title lookup that reached the fake and stalled (<see cref="StallTitles"/>).</summary>
    public SemaphoreSlim TitleStalled { get; } = new(0);

    public bool IgnoreRequestedBy { get; set; }

    /// <summary>Plays a server that ignores <c>skip</c> on the account list (always the first page).</summary>
    public bool IgnoreUserSkip { get; set; }

    public bool Has4k { get; set; }

    /// <summary>A raw request list body sent instead of <see cref="RequestList"/>, for malformed answers.</summary>
    public string? RawRequests { get; set; }

    public JsonArray Users { get; set; } =
    [
        User(1, "owner@example.test", "Owner Person", Plex, ("plexUsername", "owner")),
        User(2, "alice@example.test", "Alice A", Plex, ("plexUsername", "alice")),
        User(3, "bob@example.test", "Bob B", Jellyfin, ("jellyfinUsername", "bob")),
    ];

    public JsonArray RequestList { get; set; } =
    [
        Request(11, 1, "movie", 100, 501, 2, 2, "2026-12-01T10:00:00.000Z"),
        Request(12, 2, "tv", 200, 502, 5, 3, "2026-11-01T10:00:00.000Z"),
        Request(13, 3, "movie", 300, 503, 1, 2, "2026-10-01T10:00:00.000Z"),
    ];

    public int ListCalls
    {
        get
        {
            lock (Calls)
            {
                return Calls.Count(c => c.StartsWith("GET /api/v1/request?", StringComparison.Ordinal));
            }
        }
    }

    public bool Saw(string call)
    {
        lock (Calls)
        {
            return Calls.Contains(call);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            TitleStalled.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (Calls)
        {
            Calls.Add($"{request.Method} {request.RequestUri.PathAndQuery}");
            if (request.Headers.Contains("X-API-User"))
            {
                ActedAs.Add($"{request.Method} {path}");
            }
        }

        if (request.Content is not null)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Calls)
            {
                Bodies[$"{request.Method} {path}"] = body;
            }
        }

        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }

        if (Stall)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _stallsCancelled);
                throw;
            }
        }

        if (!request.Headers.TryGetValues("X-Api-Key", out var keys) || keys.Single() != ApiKey)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[2..];
        if (StallTitles && segments is ["movie" or "tv", _])
        {
            TitleStalled.Release();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return (request.Method.Method, segments) switch
        {
            ("GET", ["request"]) => Json(RawRequests ?? ListBody(query)),
            ("GET", ["request", var id]) => Find(id) is { } found ? Json(found.ToJsonString()) : NotFound(),
            ("POST", ["request"]) => Create(request),
            ("POST", ["request", var id, "approve" or "decline"]) => Find(id) is not null ? Json("{}") : NotFound(),
            ("DELETE", ["request", var id]) => Find(id) is not null ? new HttpResponseMessage(HttpStatusCode.NoContent) : NotFound(),
            ("POST", ["media", _, _]) => Json("{}"),
            ("GET", ["movie", var id]) => Title("title", "releaseDate", id),
            ("GET", ["tv", var id]) => Title("name", "firstAirDate", id),
            ("GET", ["search"]) => Json("""
                {"page":1,"results":[
                  {"id":100,"mediaType":"movie","title":"Synthetic Movie One","releaseDate":"2021-05-01","mediaInfo":{"status":2}},
                  {"id":400,"mediaType":"movie","title":"Fresh Movie","releaseDate":"2024-01-01"},
                  {"id":500,"mediaType":"movie","title":"HD Only Movie","releaseDate":"2022-01-01","mediaInfo":{"status":5,"status4k":1}},
                  {"id":7,"mediaType":"person","name":"Some Person"}]}
                """),
            ("GET", ["user"]) => Json(UserPage(query)),
            ("GET", ["service", _]) => Json(Has4k ? """[{"id":0,"is4k":false},{"id":1,"is4k":true}]""" : """[{"id":0,"is4k":false}]"""),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Like Seerr: the call acts as <c>X-API-User</c> (else the first account), and whether the request starts approved
    /// depends on that acting account, never on a <c>userId</c> in the body.
    /// </summary>
    private HttpResponseMessage Create(HttpRequestMessage request)
    {
        if (Bodies["POST /api/v1/request"].Contains("\"mediaId\":999", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.Conflict);
        }

        var actor = request.Headers.TryGetValues("X-API-User", out var users) ? int.Parse(users.Single(), System.Globalization.CultureInfo.InvariantCulture) : AdminId;
        if (!Users.Any(u => (int)u!["id"]! == actor))
        {
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }

        var status = actor == AdminId ? 2 : 1;
        lock (Calls)
        {
            Created.Add((actor, status));
        }

        return Json($$"""{"id":99,"status":{{status}}}""", HttpStatusCode.Created);
    }

    private string UserPage(System.Collections.Specialized.NameValueCollection query)
    {
        var take = int.Parse(query["take"] ?? "20", System.Globalization.CultureInfo.InvariantCulture);
        var skip = IgnoreUserSkip ? 0 : int.Parse(query["skip"] ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["pageInfo"] = new JsonObject { ["results"] = Users.Count },
            ["results"] = new JsonArray([.. Users.Skip(skip).Take(take).Select(u => u!.DeepClone())]),
        }.ToJsonString();
    }

    private string ListBody(System.Collections.Specialized.NameValueCollection query)
    {
        var items = RequestList.OfType<JsonObject>().Where(r =>
            IgnoreRequestedBy || ((query["requestedBy"] is not { } by || r["requestedBy"]!["id"]!.ToString() == by) &&
            (query["mediaType"] is not ("movie" or "tv") || r["type"]!.GetValue<string>() == query["mediaType"]))).ToList();
        var take = int.Parse(query["take"] ?? "20", System.Globalization.CultureInfo.InvariantCulture);
        var skip = int.Parse(query["skip"] ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["pageInfo"] = new JsonObject { ["results"] = items.Count },
            ["results"] = new JsonArray([.. items.Skip(skip).Take(take).Select(i => i.DeepClone())]),
        }.ToJsonString();
    }

    private JsonObject? Find(string id) => RequestList.OfType<JsonObject>().FirstOrDefault(r => r["id"]!.ToString() == id);

    private static HttpResponseMessage Title(string titleField, string dateField, string id) => id switch
    {
        "100" => Json(new JsonObject { ["id"] = 100, [titleField] = "Synthetic Movie One", [dateField] = "2021-05-01", ["mediaInfo"] = new JsonObject { ["status"] = 2 } }.ToJsonString()),
        "200" => Json(new JsonObject
        {
            ["id"] = 200,
            [titleField] = "Synthetic Series",
            [dateField] = "2019-03-01",
            ["seasons"] = new JsonArray([.. new[] { (0, 2), (1, 8), (3, 10), (2, 9) }.Select(s => (JsonNode)new JsonObject { ["seasonNumber"] = s.Item1, ["episodeCount"] = s.Item2 })]),
        }.ToJsonString()),
        "300" => Json(new JsonObject { ["id"] = 300, [titleField] = "Declined Movie", [dateField] = "2020-02-02" }.ToJsonString()),
        _ => NotFound(),
    };

    public static JsonObject User(int id, string email, string displayName, int userType, params (string Field, string Value)[] names)
    {
        var user = new JsonObject { ["id"] = id, ["email"] = email, ["displayName"] = displayName, ["userType"] = userType, ["plexToken"] = "synthetic-plex-token-of-" + id };
        foreach (var (field, value) in names)
        {
            user[field] = value;
        }

        return user;
    }

    public static JsonObject Request(int id, int status, string type, int tmdbId, int mediaId, int mediaStatus, int requestedBy, string created) => new()
    {
        ["id"] = id,
        ["status"] = status,
        ["type"] = type,
        ["is4k"] = false,
        ["createdAt"] = created,
        ["media"] = new JsonObject { ["id"] = mediaId, ["tmdbId"] = tmdbId, ["mediaType"] = type, ["status"] = mediaStatus },
        ["requestedBy"] = requestedBy switch
        {
            1 => User(1, "owner@example.test", "Owner Person", Plex, ("plexUsername", "owner")),
            2 => User(2, "alice@example.test", "Alice A", Plex, ("plexUsername", "alice")),
            _ => User(3, "bob@example.test", "Bob B", Jellyfin, ("jellyfinUsername", "bob")),
        },
        ["seasons"] = type == "tv" ? new JsonArray(new JsonObject { ["seasonNumber"] = 1 }) : new JsonArray(),
    };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not found"}""") };

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
