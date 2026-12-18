using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Web.Compat;
using HomePort.Web.Hosting;

namespace HomePort.Web.Homepage;

/// <summary>
/// <c>GET /api/v2/homepage/image</c>: artwork from Plex, Emby or Jellyfin through the server, so their tokens stay
/// here. Unlike Organizr, the caller must pass the gate of the widget named by <c>source</c>. Images are cached in
/// <c>&lt;DataPath&gt;/cache/images</c> for 7 days and only ever served through this route, never as static files.
/// </summary>
internal static partial class HomepageImages
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);

    public const int MaxDimension = 4000;

    public const int MaxBytes = 10 * 1024 * 1024;

    public const string JpegContentType = "image/jpeg";

    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(12);
    private static long _lastSweepTicks;

    /// <summary>A small grey JPEG for anything that can't be shown (HTTP 200, as Organizr does).</summary>
    internal static readonly byte[] Placeholder = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDABALDA4MChAODQ4SERATGCgaGBYWGDEjJR0oOjM9PDkzODdASFxOQERXRTc4UG1RV19iZ2hnPk1xeXBkeFxlZ2P/2wBDARESEhgVGC8aGi9jQjhCY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2P/wAARCAAUAB4DASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwCCiiitzIKKKKACiiigAooooA//2Q==");

    public static async Task<IResult> GetAsync(HttpContext http, HomepageWidgets widgets, HomePortOptions options, TimeProvider time, ILoggerFactory loggers)
    {
        var query = http.Request.Query;
        if (widgets.Find(query["source"]) is not { } widget)
        {
            return PlaceholderResult();
        }

        var (context, failure) = await HomepageGate.CheckAsync(http, widget, CompatAccess.GroupOf(http));
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        if (string.IsNullOrWhiteSpace(query["img"]) || Dimension(query["height"]) is not { } height || Dimension(query["width"]) is not { } width)
        {
            return PlaceholderResult();
        }

        var request = new HomepageImageRequest(query["img"].ToString(), height, width, NullIfEmpty(query["type"]));
        var path = CachePath(options, widget.Type, request);
        var now = time.GetUtcNow().UtcDateTime;
        // Organizr's clients add "$<random>" to the key to ask for a fresh copy.
        var forceRefresh = query["key"].ToString().Contains('$', StringComparison.Ordinal);
        if (!forceRefresh && IsFresh(path, now) && await ReadCachedAsync(path, http.RequestAborted) is { } cached)
        {
            return ImageResult(http, cached);
        }

        byte[]? loaded = null;
        try
        {
            loaded = await widget.Create().LoadImageAsync(request, context!);
        }
        catch (Exception exception) when ((exception is HttpRequestException or TaskCanceledException or IOException) && !http.RequestAborted.IsCancellationRequested)
        {
            // The exception text can carry the upstream URL (and with it a token), so only its type is logged.
            LogUpstreamFailed(loggers.CreateLogger(typeof(HomepageImages)), widget.Type, exception.GetType().Name);
        }

        if (loaded is { Length: > 0 and <= MaxBytes } && ContentTypeOf(loaded) is not null)
        {
            await WriteCacheAsync(path, loaded, now, http.RequestAborted);
            return ImageResult(http, loaded);
        }

        // Upstream down or not an image: an expired copy beats the placeholder.
        return await ReadCachedAsync(path, http.RequestAborted) is { } stale ? ImageResult(http, stale) : PlaceholderResult();
    }

    /// <summary>
    /// The cache file for a request. The name is a hash of what was asked for (not the client's <c>key</c>), so one
    /// caller can't replace the artwork another sees, and no request text ever becomes part of a path.
    /// </summary>
    internal static string CachePath(HomePortOptions options, string source, HomepageImageRequest request)
    {
        var identity = string.Join('\n', source, request.Image, request.Height.ToString(CultureInfo.InvariantCulture),
            request.Width.ToString(CultureInfo.InvariantCulture), request.ImageType ?? string.Empty);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(CacheFolder(options), $"{source}-{hash}.jpg");
    }

    internal static string CacheFolder(HomePortOptions options) => Path.Combine(options.ResolvedDataPath, "cache", "images");

    /// <summary>The image type from its first bytes (JPEG, PNG, GIF or WebP), or null for anything else, SVG and HTML included.</summary>
    internal static string? ContentTypeOf(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? JpegContentType
        : bytes.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? "image/gif"
        : bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : null;

    private static IResult ImageResult(HttpContext http, byte[] bytes)
    {
        // Gated content: browsers may keep it briefly, shared caches never.
        http.Response.Headers.CacheControl = "private, max-age=3600";
        return Results.Bytes(bytes, ContentTypeOf(bytes) ?? JpegContentType);
    }

    private static IResult PlaceholderResult() => Results.Bytes(Placeholder, JpegContentType);

    private static int? Dimension(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is > 0 and <= MaxDimension ? number : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsFresh(string path, DateTime now) =>
        File.Exists(path) && now - File.GetLastWriteTimeUtc(path) < CacheLifetime;

    private static async Task<byte[]?> ReadCachedAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task WriteCacheAsync(string path, byte[] bytes, DateTime now, CancellationToken cancellationToken)
    {
        var folder = PrivateDirectory.Ensure(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, path, overwrite: true);
        }
        catch (IOException)
        {
            // Another request wrote the same image a moment ago; theirs is as good as ours.
            TryDelete(new FileInfo(temporary));
        }

        SweepExpired(folder, now);
    }

    /// <summary>Now and then, deletes cached images (and leftover temporary files) older than <see cref="CacheLifetime"/>.</summary>
    private static void SweepExpired(DirectoryInfo folder, DateTime now)
    {
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (now.Ticks - last < SweepInterval.Ticks || Interlocked.CompareExchange(ref _lastSweepTicks, now.Ticks, last) != last)
        {
            return;
        }

        foreach (var file in folder.EnumerateFiles())
        {
            if (now - file.LastWriteTimeUtc >= CacheLifetime)
            {
                TryDelete(file);
            }
        }
    }

    private static void TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
        }
        catch (IOException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Homepage image for '{Source}' couldn't be loaded ({Error}).")]
    private static partial void LogUpstreamFailed(ILogger logger, string source, string error);
}
