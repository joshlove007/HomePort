using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace HomePort.Tests.TautulliHomepage;

/// <summary>
/// A stand-in Tautulli with synthetic stats. Like the real one it answers every command at <c>/api/v2</c> in its
/// <c>{"response": {...}}</c> envelope and refuses a missing or wrong API key (401, result error). Records every request.
/// </summary>
internal sealed class FakeTautulli : HttpMessageHandler
{
    public const string BaseUrl = "http://tautulli.test:8181";

    public const string ApiKey = "synthetic-tautulli-key-7c1e";

    /// <summary>Text in the exception thrown when <see cref="Down"/>; it must never reach a log or a response.</summary>
    public const string ErrorDetail = "unreachable http://tautulli.test:8181/api/v2?apikey=leaky-detail";

    public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 4, 2, 4, 2];

    public ConcurrentQueue<string> Requests { get; } = new();

    public bool Down { get; set; }

    /// <summary>Every answer is a 200 whose body breaks while it's read, as a corrupt gzip body does.</summary>
    public bool Junk { get; set; }

    /// <summary>Every answer sends its headers and then never sends the body.</summary>
    public bool Stall { get; set; }

    private int _stalledReadsCancelled;
    private int _stallsDroppedUnread;

    /// <summary>Reads of a stalled body (<see cref="Stall"/>) that started and were then cancelled.</summary>
    public int StalledReadsCancelled => Volatile.Read(ref _stalledReadsCancelled);

    /// <summary>Stalled bodies disposed without a read of them being cancelled (a timeout that struck before the first read).</summary>
    public int StallsDroppedUnread => Volatile.Read(ref _stallsDroppedUnread);

    /// <summary>When set, the JSON commands answer with this body instead.</summary>
    public string? RawBody { get; set; }

    public object[] Users { get; set; } =
    [
        new { user_id = 1, username = "alice-viewer", friendly_name = "Alice", email = "alice@example.invalid", thumb = "https://plex.tv/users/a/avatar" },
        new { user_id = 2, username = "bob-viewer", friendly_name = "", email = "bob@example.invalid" },
    ];

    public int Count(string command) => Requests.Count(request => request.Contains($"cmd={command}", StringComparison.Ordinal));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue(uri.PathAndQuery);
        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }

        if (Junk)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) });
        }

        if (Stall)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(() => Interlocked.Increment(ref _stalledReadsCancelled), () => Interlocked.Increment(ref _stallsDroppedUnread))) });
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var header = request.Headers.TryGetValues("X-Api-Key", out var values) ? values.Single() : null;
        if (uri.AbsolutePath != "/api/v2" || (query["apikey"] ?? header) != ApiKey)
        {
            return Task.FromResult(Json(new { response = new { result = "error", message = "Invalid apikey", data = new { } } }, HttpStatusCode.Unauthorized));
        }

        if (query["cmd"] == "pms_image_proxy")
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) });
        }

        if (RawBody is not null)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RawBody, Encoding.UTF8, "application/json") });
        }

        object? data = query["cmd"] switch
        {
            "get_home_stats" => HomeStats(query["stat_id"]),
            "get_libraries_table" => new { draw = 1, recordsTotal = 3, recordsFiltered = 3, data = Libraries() },
            "get_users" => Users,
            _ => null,
        };
        return Task.FromResult(data is null
            ? Json(new { response = new { result = "error", message = "Unknown command", data = new { } } })
            : Json(new { response = new { result = "success", message = (string?)null, data } }));
    }

    /// <summary>
    /// As Tautulli answers: with a <c>stat_id</c>, that stat (an empty list when there's none); without one, only the
    /// cards switched on for its own dashboard, which here leaves out the platforms.
    /// </summary>
    public static object HomeStats(string? statId)
    {
        var all = AllHomeStats();
        return statId is { Length: > 0 }
            ? all.FirstOrDefault(stat => stat.Id == statId).Stat ?? Array.Empty<object>()
            : all.Where(stat => stat.Id != "top_platforms").Select(stat => stat.Stat).ToArray();
    }

    private static (string Id, object Stat)[] AllHomeStats() =>
    [
        ("top_movies", new
        {
            stat_id = "top_movies", stat_type = "total_plays", rows = new object[]
            {
                new { title = "Synthetic Film", year = 2020, rating_key = 42, section_id = 1, thumb = "/library/metadata/42/thumb/9", total_plays = 12, total_duration = 36000, guid = "plex://movie/abc" },
                new { title = "Hidden Home Video", year = 2019, rating_key = 44, section_id = 9, thumb = "/library/metadata/44/thumb/1", total_plays = 3, total_duration = 600 },
            },
        }),
        ("popular_tv", new
        {
            stat_id = "popular_tv",
            // Twelve shows: the card shows the first five, the compat data the first ten.
            rows = new object[] { new { title = "Example Show", rating_key = 200, section_id = 2, thumb = "", grandparent_thumb = "/library/metadata/200/thumb/7", art = "/library/metadata/200/art/3", users_watched = 4, total_plays = 30 } }
                .Concat(Enumerable.Range(1, 11).Select(n => (object)new { title = $"Show {n}", rating_key = 210 + n, section_id = 2, grandparent_thumb = $"/library/metadata/{210 + n}/thumb/1", users_watched = 1 }))
                .ToArray(),
        }),
        ("top_users", new
        {
            stat_id = "top_users", stat_type = "total_duration", rows = new object[]
            {
                new { user = "alice-viewer", friendly_name = "Alice", user_id = 1, user_thumb = "https://plex.tv/users/a/avatar", total_plays = 40, total_duration = 93_600 },
            },
        }),
        ("top_platforms", new
        {
            stat_id = "top_platforms", stat_type = "total_plays", rows = new object[]
            {
                new { platform = "android", platform_name = "Android", total_plays = 25, total_duration = 5000 },
            },
        }),
        ("last_watched", new { stat_id = "last_watched", rows = new object[] { new { title = "Not shown", user = "carol-viewer", thumb = "/library/metadata/77/thumb/1" } } }),
    ];

    private static object[] Libraries() =>
    [
        new { section_id = 1, section_name = "Films", section_type = "movie", count = 1234, plays = 772, duration = 1000, library_thumb = "/:/resources/movie.png" },
        new { section_id = 2, section_name = "Series", section_type = "show", count = 62, parent_count = 240, child_count = 3745, plays = 1 },
        new { section_id = 9, section_name = "Home videos", section_type = "movie", count = 5, plays = 0 },
    ];

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    /// <summary>A body that fails like a corrupt compressed stream does.</summary>
    private sealed class BrokenStream : MemoryStream
    {
        public BrokenStream()
            : base([1, 2, 3])
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidDataException("corrupt gzip");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InvalidDataException("corrupt gzip"));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(new InvalidDataException("corrupt gzip"));
    }

    /// <summary>
    /// A body that never arrives: reads wait until they're cancelled. Reports once how the reader gave up on it: a read in
    /// progress it cancelled, or the body disposed unread.
    /// </summary>
    private sealed class StallingStream(Action readCancelled, Action droppedUnread) : MemoryStream
    {
        private int _reported;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read asynchronously.");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Report(readCancelled);
                throw;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        // A timeout that struck before the first read leaves the body unread and disposed. Disposal after a cancelled read
        // reports nothing more: only the first outcome counts.
        protected override void Dispose(bool disposing)
        {
            Report(droppedUnread);
            base.Dispose(disposing);
        }

        private void Report(Action outcome)
        {
            if (Interlocked.Exchange(ref _reported, 1) == 0)
            {
                outcome();
            }
        }
    }
}
