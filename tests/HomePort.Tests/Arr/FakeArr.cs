using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace HomePort.Tests.Arr;

/// <summary>
/// A stand-in for Sonarr, Radarr and Lidarr's API (any host) with synthetic data. Like the real apps it answers 401
/// without the right <c>X-Api-Key</c> header (and never accepts the key in the query string).
/// </summary>
internal sealed class FakeArr : HttpMessageHandler
{
    public const string SonarrUrl = "http://sonarr.test:8989";
    public const string RadarrUrl = "http://radarr.test:7878";
    public const string LidarrUrl = "http://lidarr.test:8686";

    public const string ApiKey = "syntheticarrkey0123456789abcdef";

    /// <summary>Text in the exception thrown for a host that's down; it must never reach a log or a response.</summary>
    public const string ErrorDetail = "unreachable http://arr.test/?apikey=leaky-detail";

    /// <summary>The API key each host accepts; hosts not listed accept <see cref="ApiKey"/>.</summary>
    public Dictionary<string, string> Keys { get; } = [];

    public HashSet<string> DownHosts { get; } = [];

    public JsonNode Calendar { get; set; } = new JsonArray();

    public JsonNode Queue { get; set; } = new JsonObject { ["page"] = 1, ["totalRecords"] = 0, ["records"] = new JsonArray() };

    /// <summary>The body of the connection test's root folder call.</summary>
    public string RootFolders { get; set; } = """[{"path":"/media/tv","freeSpace":1}]""";

    /// <summary>A raw body sent for every calendar and queue call instead of the JSON above.</summary>
    public string? RawBody { get; set; }

    /// <summary>Send the headers, then never finish the body.</summary>
    public bool Stall { get; set; }

    private int _stalledReadsCancelled;

    /// <summary>Reads of a stalled body (<see cref="Stall"/>) that the reader gave up on.</summary>
    public int StalledReadsCancelled => Volatile.Read(ref _stalledReadsCancelled);

    /// <summary>Claim a body bigger than the client reads.</summary>
    public bool Huge { get; set; }

    /// <summary>Every request as <c>GET host/path?query key=yes|no</c>.</summary>
    public List<string> Requests { get; } = [];

    public int Count(string pathPart)
    {
        lock (Requests)
        {
            return Requests.Count(r => r.Contains(pathPart, StringComparison.Ordinal));
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var key = request.Headers.TryGetValues("X-Api-Key", out var values) ? values.Single() : null;
        lock (Requests)
        {
            Requests.Add($"{request.Method} {uri.Host}{uri.PathAndQuery} key={(key is null ? "no" : "yes")}");
        }

        if (DownHosts.Contains(uri.Host))
        {
            throw new HttpRequestException(ErrorDetail);
        }

        if (key != Keys.GetValueOrDefault(uri.Host, ApiKey))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }

        var path = uri.AbsolutePath;
        if (path.EndsWith("/rootfolder", StringComparison.Ordinal))
        {
            return Task.FromResult(Json(RootFolders));
        }

        var body = path.EndsWith("/calendar", StringComparison.Ordinal) ? Calendar.ToJsonString()
            : path.EndsWith("/queue", StringComparison.Ordinal) ? Queue.ToJsonString()
            : null;
        if (body is null)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        if (Stall)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(() => Interlocked.Increment(ref _stalledReadsCancelled))) });
        }

        var response = Json(RawBody ?? body);
        if (Huge)
        {
            response.Content.Headers.ContentLength = 64L * 1024 * 1024;
        }

        return Task.FromResult(response);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static JsonObject Episode(int id, string series, int season, int episode, string title, DateTimeOffset airs, bool hasFile = false, bool monitored = true) => new()
    {
        ["id"] = id,
        ["seriesId"] = id * 10,
        ["seasonNumber"] = season,
        ["episodeNumber"] = episode,
        ["title"] = title,
        ["airDate"] = airs.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        ["airDateUtc"] = airs.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        ["hasFile"] = hasFile,
        ["monitored"] = monitored,
        ["series"] = new JsonObject { ["title"] = series, ["path"] = "/media/tv/" + series },
    };

    public static JsonObject Movie(int id, string title, int year, DateOnly? cinema = null, DateOnly? digital = null, DateOnly? physical = null) => new()
    {
        ["id"] = id,
        ["title"] = title,
        ["year"] = year,
        ["inCinemas"] = Date(cinema),
        ["digitalRelease"] = Date(digital),
        ["physicalRelease"] = Date(physical),
        ["hasFile"] = false,
        ["monitored"] = true,
    };

    public static JsonObject Album(int id, string artist, string title, DateOnly release, double percentOfTracks = 0) => new()
    {
        ["id"] = id,
        ["title"] = title,
        ["releaseDate"] = Date(release),
        ["monitored"] = true,
        ["artist"] = new JsonObject { ["artistName"] = artist },
        ["statistics"] = new JsonObject { ["percentOfTracks"] = percentOfTracks },
    };

    public static JsonObject Download(int id, string series, int season, int episode, string status, long size, long sizeLeft, string? timeLeft,
        string trackedStatus = "ok", string trackedState = "downloading") => new()
    {
        ["id"] = id,
        ["title"] = $"{series}.S{season:00}E{episode:00}.1080p.WEB",
        ["status"] = status,
        ["trackedDownloadStatus"] = trackedStatus,
        ["trackedDownloadState"] = trackedState,
        ["size"] = size,
        ["sizeleft"] = sizeLeft,
        ["timeleft"] = timeLeft,
        ["protocol"] = "torrent",
        ["downloadClient"] = "qBittorrent",
        ["downloadId"] = "SYNTHETICHASH0123456789",
        ["outputPath"] = "/downloads/secret-folder/" + series,
        ["indexer"] = "Synthetic indexer",
        ["series"] = new JsonObject { ["title"] = series },
        ["episode"] = new JsonObject { ["seasonNumber"] = season, ["episodeNumber"] = episode, ["title"] = "Pilot" },
    };

    private static string? Date(DateOnly? date) => date is { } day ? day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + "T00:00:00Z" : null;

    /// <summary>A body that never ends: each read waits until it's cancelled.</summary>
    private sealed class StallingStream(Action cancelled) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled();
                throw;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
