using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace HomePort.Tests.PlexHomepage;

/// <summary>
/// A stand-in Plex Media Server with synthetic content. Like the real one it refuses requests without the right
/// <c>X-Plex-Token</c> (401). Records every request so tests can check what was asked for and that the token never
/// travelled in a URL.
/// </summary>
internal sealed class FakePlex : HttpMessageHandler
{
    public const string Token = "synthetic-plex-token-5f2c";

    public const string MachineId = "0123abcd4567ef89";

    public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 9, 8, 7];

    public ConcurrentQueue<(string PathAndQuery, string? Token)> Requests { get; } = new();

    /// <summary>When set, every request gets this status.</summary>
    public HttpStatusCode? FailWith { get; set; }

    /// <summary>When true, every answer is a 200 whose body breaks while it's read, as a corrupt gzip body does.</summary>
    public bool Junk { get; set; }

    private int _stalledReads;
    private int _stalledReadsCancelled;

    /// <summary>When true, every answer sends its headers and then never sends the body.</summary>
    public bool Stall { get; set; }

    /// <summary>Reads of a stalled body that started; only cancellation ever ends one.</summary>
    public int StalledReads => Volatile.Read(ref _stalledReads);

    /// <summary>Reads of a stalled body that ended because the reader cancelled them.</summary>
    public int StalledReadsCancelled => Volatile.Read(ref _stalledReadsCancelled);

    /// <summary>When set, every 200 answer except artwork has this body instead of the content below.</summary>
    public string? RawBody { get; set; }

    /// <summary>When true, every request fails as if the server were down.</summary>
    public bool Unreachable { get; set; }

    public int CountPath(string path) => Requests.Count(request => request.PathAndQuery.Split('?')[0] == path);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = request.Headers.TryGetValues("X-Plex-Token", out var values) ? values.Single() : null;
        var uri = request.RequestUri!;
        Requests.Enqueue((uri.PathAndQuery, token));
        if (Unreachable)
        {
            throw new HttpRequestException($"Connection refused ({uri})");
        }

        if (Junk)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) });
        }

        if (Stall)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(this)) });
        }

        if (FailWith is { } status)
        {
            return Task.FromResult(new HttpResponseMessage(status));
        }

        if (token != Token)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }

        if (RawBody is not null && uri.AbsolutePath != "/photo/:/transcode")
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RawBody, Encoding.UTF8, "application/json") });
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        return Task.FromResult(uri.AbsolutePath switch
        {
            "/identity" => Json(new { MediaContainer = new { machineIdentifier = MachineId } }),
            "/library/sections" => Json(new
            {
                MediaContainer = new
                {
                    Directory = new object[]
                    {
                        new { key = "1", title = "Films", type = "movie" },
                        new { key = "2", title = "Series", type = "show" },
                        new { key = "9", title = "Home videos", type = "movie" },
                    },
                },
            }),
            "/status/sessions" => Json(new { MediaContainer = new { Metadata = Sessions() } }),
            "/hubs/home/recentlyAdded" => Json(new { MediaContainer = new { Metadata = Recent(query["type"], now) } }),
            "/playlists" => Json(new
            {
                MediaContainer = new
                {
                    Metadata = new object[]
                    {
                        new { ratingKey = "10", key = "/playlists/10/items", title = "Road Trip!", playlistType = "video", composite = "/playlists/10/composite/1" },
                        new { ratingKey = "11", key = "/playlists/11/items", title = "My PRIVATE stash", playlistType = "video" },
                        new { ratingKey = "12", key = "/playlists/12/items", title = "Tunes", playlistType = "audio" },
                    },
                },
            }),
            "/playlists/10/items" => Json(new
            {
                MediaContainer = new
                {
                    Metadata = new object[]
                    {
                        new { ratingKey = "101", type = "movie", title = "Desert Drive", year = 2001, thumb = "/library/metadata/101/thumb/5", addedAt = now - 90_000 },
                        new { ratingKey = "102", type = "movie", title = "Coast Road", year = 2002, thumb = "/library/metadata/102/thumb/5", addedAt = now - 90_000 },
                    },
                },
            }),
            "/library/metadata/42" => Json(new
            {
                MediaContainer = new
                {
                    Metadata = new object[]
                    {
                        new
                        {
                            ratingKey = "42", type = "movie", title = "Synthetic Film", year = 2020, summary = "A test.", rating = 7.5, studio = "Test Studio",
                            tagline = "Only a test", guid = "plex://movie/abc", librarySectionID = 1, thumb = "/library/metadata/42/thumb/9",
                            Genre = new object[] { new { tag = "Drama" } },
                            Role = new object[] { new { tag = "Ann Example", role = "Lead", thumb = "https://metadata.example/ann.jpg" } },
                        },
                    },
                },
            }),
            "/library/metadata/200" => Json(new { MediaContainer = new { Metadata = new object[] { new { ratingKey = "200", type = "show", title = "Example Show", librarySectionID = 2 } } } }),
            "/library/metadata/43" => Json(new { MediaContainer = new { size = 0 } }),
            "/library/metadata/44" => Json(new { MediaContainer = new { Metadata = new object[] { new { ratingKey = "44", type = "movie", title = "Excluded Home Video", librarySectionID = 9 } } } }),
            "/library/metadata/45" => Json(new { MediaContainer = new { Metadata = new object[] { new { ratingKey = "45", type = "movie", title = "Excluded Recent", librarySectionID = "7" } } } }),
            "/search" => Json(new { MediaContainer = new { Metadata = Search(query["query"]) } }),
            "/photo/:/transcode" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
    }

    private static object[] Sessions() =>
    [
        new
        {
            ratingKey = "201", type = "episode", title = "Pilot", grandparentTitle = "Example Show", parentIndex = 1, index = 2, librarySectionID = "2",
            grandparentThumb = "/library/metadata/200/thumb/7", grandparentArt = "/library/metadata/200/art/7", viewOffset = 600_000, duration = 1_200_000,
            User = new { id = "1", title = "alice-viewer", thumb = "https://plex.tv/users/abc/avatar" },
            Player = new { address = "10.1.2.3", device = "TV", machineIdentifier = "player-1", platform = "Android", product = "Plex for Android", state = "paused" },
            Session = new { id = "s1", bandwidth = 8000, location = "lan" },
            TranscodeSession = new { progress = 75.5, throttled = true, videoDecision = "transcode", audioDecision = "copy", videoCodec = "h264", sourceVideoCodec = "hevc" },
            Media = new object[] { new { videoResolution = "1080", container = "mkv", Part = new object[] { new { decision = "transcode" } } } },
        },
        new
        {
            ratingKey = "301", type = "movie", title = "Hidden Home Video", librarySectionID = 9, thumb = "/library/metadata/301/thumb/1",
            User = new { title = "bob-viewer" }, Player = new { address = "10.9.9.9", state = "playing" },
        },
        new
        {
            ratingKey = "401", type = "clip", title = "Live channel",
            User = new { title = "carol-viewer" }, Player = new { address = "10.4.4.4", state = "playing" },
        },
    ];

    /// <summary>Everything whose title contains the query (ignoring case), one item per library, two of them in excluded ones.</summary>
    private static object[] Search(string? query) =>
    [
        .. new[]
        {
            new { ratingKey = "801", type = "movie", title = "Synthetic Road", librarySectionID = "1", thumb = "/library/metadata/801/thumb/1" },
            new { ratingKey = "802", type = "show", title = "Road Stories", librarySectionID = "2", thumb = "/library/metadata/802/thumb/1" },
            new { ratingKey = "803", type = "movie", title = "Road Home Video", librarySectionID = "9", thumb = "/library/metadata/803/thumb/1" },
            new { ratingKey = "804", type = "movie", title = "Road Unlisted", librarySectionID = "5", thumb = "/library/metadata/804/thumb/1" },
        }.Where(item => query is { Length: > 0 } && item.title.Contains(query, StringComparison.OrdinalIgnoreCase)),
    ];

    private static object[] Recent(string? type, long now) => type switch
    {
        "1" =>
        [
            new { ratingKey = "501", type = "movie", title = "Older Film", year = 1999, librarySectionID = 1, thumb = "/library/metadata/501/thumb/1", addedAt = now - 50_000 },
            new { ratingKey = "502", type = "movie", title = "Brand New Film", year = 2024, librarySectionID = 1, thumb = "/library/metadata/502/thumb/1", addedAt = now - 60 },
            new { ratingKey = "503", type = "movie", title = "Excluded Film", year = 2010, librarySectionID = 7, thumb = "/library/metadata/503/thumb/1", addedAt = now - 100 },
        ],
        "2" =>
        [
            new { ratingKey = "601", type = "season", title = "Season 3", parentTitle = "Example Show", librarySectionID = "2", thumb = "/library/metadata/601/thumb/1", addedAt = now - 20_000 },
        ],
        "8" =>
        [
            new { ratingKey = "701", type = "album", title = "Synthetic Album", parentTitle = "Test Band", librarySectionID = 3, thumb = "/library/metadata/701/thumb/1", addedAt = now - 30_000 },
        ],
        _ => [],
    };

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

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

    /// <summary>A body that never arrives: reads wait until they're cancelled, and the fake counts both.</summary>
    private sealed class StallingStream(FakePlex owner) : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read asynchronously.");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner._stalledReads);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref owner._stalledReadsCancelled);
                throw;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}