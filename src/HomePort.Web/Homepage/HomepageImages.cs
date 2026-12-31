using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Web.Compat;
using HomePort.Web.Hosting;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Homepage;

/// <summary>
/// <c>GET /api/v2/homepage/image</c>: artwork from Plex, Emby or Jellyfin through the server, so their tokens stay
/// here. Unlike Organizr, the caller must pass the gate of the widget named by <c>source</c>. Images are cached in
/// <c>&lt;DataPath&gt;/cache/images</c> for 7 days and only ever served through this route, never as static files.
/// Sizes are snapped to a few fixed steps and image types to a short list, and the folder has a total size cap (least
/// recently used images go first), so callers can't fill the data volume by asking for endless variants.
/// </summary>
internal static partial class HomepageImages
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);

    public const int MaxDimension = 4000;

    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>The sizes images are fetched and cached at: a requested height or width is rounded up to one of these.</summary>
    internal static readonly int[] SizeSteps = [100, 150, 200, 300, 400, 600, 800, 1200, 1600, 2400];

    /// <summary>The Emby/Jellyfin image types the proxy passes on (<c>type</c>); anything else is refused.</summary>
    internal static readonly string[] ImageTypes = ["Primary", "Backdrop", "Thumb", "Logo", "Banner"];

    public const string JpegContentType = "image/jpeg";

    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(12);
    private static long _lastSweepTicks;
    private static readonly Lock CapLock = new();
    private const string TemporarySuffix = ".tmp";

    /// <summary>A temporary cache file this old is a leftover from a crashed write, not one in progress.</summary>
    internal static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(5);

    /// <summary>A small grey JPEG for anything that can't be shown (HTTP 200, as Organizr does).</summary>
    internal static readonly byte[] Placeholder = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDABALDA4MChAODQ4SERATGCgaGBYWGDEjJR0oOjM9PDkzODdASFxOQERXRTc4UG1RV19iZ2hnPk1xeXBkeFxlZ2P/2wBDARESEhgVGC8aGi9jQjhCY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2NjY2P/wAARCAAUAB4DASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwCCiiitzIKKKKACiiigAooooA//2Q==");

    public static async Task<IResult> GetAsync(
        HttpContext http, HomepageWidgets widgets, HomePortOptions options, IOptions<HomepageImageOptions> imageOptions, TimeProvider time, ILoggerFactory loggers)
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

        string? imageType = null;
        if (!string.IsNullOrWhiteSpace(query["type"]) && (imageType = KnownImageType(query["type"])) is null)
        {
            return OrganizrResponse.Error("type is invalid", StatusCodes.Status422UnprocessableEntity);
        }

        var request = new HomepageImageRequest(query["img"].ToString(), Snap(height), Snap(width), imageType);
        var component = widget.Create();
        var path = CachePath(options, widget.Type, request, await component.ImageCacheScopeAsync(context!));
        var now = time.GetUtcNow().UtcDateTime;
        if (!MayCallUpstream(http, options))
        {
            // <img> tags can't send a custom header, so this route can't require one like the data route. Instead a
            // request another site's page may have triggered (with the visitor's cookie) only gets what's already
            // cached: it never makes HomePort call the app, and can't force a refresh. A widget that re-checks cached
            // images might have to ask its app to do so, so it gets the placeholder here.
            return !component.ChecksCachedImages && await ReadCachedAsync(path, http.RequestAborted) is { } cachedOnly
                ? ImageResult(http, cachedOnly)
                : PlaceholderResult();
        }

        // Organizr's clients add "$<random>" to the key to ask for a fresh copy.
        var forceRefresh = query["key"].ToString().Contains('$', StringComparison.Ordinal);
        if (!forceRefresh && IsFresh(path, now) && await ReadCachedAsync(path, http.RequestAborted) is { } cached)
        {
            if (!await MayServeCachedAsync(widget.Type, component, request, context!, path, http, loggers))
            {
                return PlaceholderResult();
            }

            MarkUsed(path, now);
            return ImageResult(http, cached);
        }

        byte[]? loaded = null;
        try
        {
            loaded = await component.LoadImageAsync(request, context!);
        }
        catch (HomepageImageRefusedException)
        {
            // Final: no stale copy for this caller, and none kept for anyone else.
            TryDelete(new FileInfo(path));
            return PlaceholderResult();
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
        {
            // The exception text can carry the upstream URL (and with it a token), so only its type is logged.
            LogUpstreamFailed(loggers.CreateLogger(typeof(HomepageImages)), widget.Type, exception.GetType().Name);
        }

        if (loaded is { Length: > 0 and <= MaxBytes } && ContentTypeOf(loaded) is not null)
        {
            await WriteCacheAsync(path, loaded, now, imageOptions.Value.MaxCacheBytes, http.RequestAborted);
            return ImageResult(http, loaded);
        }

        // Upstream down or not an image: an expired copy beats the placeholder, if the widget still allows it.
        return await ReadCachedAsync(path, http.RequestAborted) is { } stale && await MayServeCachedAsync(widget.Type, component, request, context!, path, http, loggers)
            ? ImageResult(http, stale)
            : PlaceholderResult();
    }

    /// <summary>
    /// The widget's <see cref="HomepageWidgetComponent.CanServeCachedImageAsync"/> for a cached copy: false (or a
    /// refusal) deletes the copy; a failure only withholds it.
    /// </summary>
    private static async Task<bool> MayServeCachedAsync(
        string source, HomepageWidgetComponent component, HomepageImageRequest request, HomepageWidgetContext context, string path, HttpContext http, ILoggerFactory loggers)
    {
        if (!component.ChecksCachedImages)
        {
            return true;
        }

        try
        {
            if (await component.CanServeCachedImageAsync(request, context))
            {
                return true;
            }
        }
        catch (HomepageImageRefusedException)
        {
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
        {
            LogUpstreamFailed(loggers.CreateLogger(typeof(HomepageImages)), source, exception.GetType().Name);
            return false;
        }

        TryDelete(new FileInfo(path));
        return false;
    }

    /// <summary>
    /// The cache file for a request. The name is a hash of what was asked for (not the client's <c>key</c>), so one
    /// caller can't replace the artwork another sees, and no request text ever becomes part of a path. A widget's
    /// <paramref name="scope"/> (see <see cref="HomepageWidgetComponent.ImageCacheScopeAsync"/>) is part of the hash.
    /// </summary>
    internal static string CachePath(HomePortOptions options, string source, HomepageImageRequest request, string? scope = null)
    {
        var identity = string.Join('\n', source, request.Image, request.Height.ToString(CultureInfo.InvariantCulture),
            request.Width.ToString(CultureInfo.InvariantCulture), request.ImageType ?? string.Empty);
        if (!string.IsNullOrEmpty(scope))
        {
            identity += "\n" + scope;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(CacheFolder(options), $"{source}-{hash}.jpg");
    }

    /// <summary>
    /// True when the request is known to come from HomePort's own pages (or the address bar), so it may make HomePort
    /// ask the app for the image. Browsers set <c>Sec-Fetch-Site</c> themselves: <c>same-origin</c> and <c>none</c> pass,
    /// anything else (another site, a sibling subdomain, a value it doesn't know) doesn't. Without that header (older
    /// browsers, scripts) the request has to show it's first-party with an <c>Origin</c> or <c>Referer</c> on HomePort's
    /// own origin or <see cref="HomePortOptions.PublicUrl"/>; scripts that send neither still get cached images.
    /// </summary>
    internal static bool MayCallUpstream(HttpContext http, HomePortOptions options) =>
        http.Request.Headers["Sec-Fetch-Site"].ToString() switch
        {
            "same-origin" or "none" => true,
            "" => IsFirstPartyPage(http.Request, options),
            _ => false,
        };

    private static bool IsFirstPartyPage(HttpRequest request, HomePortOptions options)
    {
        var page = request.Headers.Origin.ToString() is { Length: > 0 } origin ? origin : request.Headers.Referer.ToString();
        if (!Uri.TryCreate(page, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        var own = request.Host.HasValue && Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var requestOrigin) && SameOrigin(uri, requestOrigin);
        return own || (Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var publicUrl) && SameOrigin(uri, publicUrl));
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.HostName(), b.HostName(), StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    internal static string CacheFolder(HomePortOptions options) => Path.Combine(options.ResolvedDataPath, "cache", "images");

    /// <summary>The smallest size step at least as big as <paramref name="size"/>; the largest step above that.</summary>
    internal static int Snap(int size) => SizeSteps.FirstOrDefault(step => step >= size, SizeSteps[^1]);

    /// <summary>The allowed image type, spelled as the apps expect it, or null when it isn't one.</summary>
    internal static string? KnownImageType(string? value) =>
        ImageTypes.FirstOrDefault(type => string.Equals(type, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The image type from its first bytes (JPEG, PNG, GIF or WebP), or null for anything else, SVG and HTML included.</summary>
    internal static string? ContentTypeOf(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? JpegContentType
        : bytes.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? "image/gif"
        : bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : null;

    private static IResult ImageResult(HttpContext http, byte[] bytes)
    {
        // Gated content: shared caches never keep it, and the browser asks again each time, so access that was
        // taken away (a group change, a sign-out) applies to artwork at once.
        http.Response.Headers.CacheControl = "private, no-cache";
        return Results.Bytes(bytes, ContentTypeOf(bytes) ?? JpegContentType);
    }

    private static IResult PlaceholderResult() => Results.Bytes(Placeholder, JpegContentType);

    private static int? Dimension(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is > 0 and <= MaxDimension ? number : null;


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

    /// <summary>Records a cache hit, so eviction keeps images people still look at.</summary>
    private static void MarkUsed(string path, DateTime now)
    {
        try
        {
            File.SetLastAccessTimeUtc(path, now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Stores an image in the cache (atomically, through a temporary file) and keeps the folder within its cap. An
    /// image bigger than the whole cap isn't stored at all; the caller still serves it.
    /// </summary>
    /// <remarks><paramref name="writeFile"/> replaces the file write in tests (default <see cref="File.WriteAllBytesAsync(string, byte[], CancellationToken)"/>).</remarks>
    internal static async Task WriteCacheAsync(
        string path, byte[] bytes, DateTime now, long maxCacheBytes, CancellationToken cancellationToken,
        Func<string, byte[], CancellationToken, Task>? writeFile = null)
    {
        if (bytes.Length > maxCacheBytes)
        {
            return;
        }

        var folder = PrivateDirectory.Ensure(Path.GetDirectoryName(path)!);
        var temporary = new FileInfo($"{path}.{Guid.NewGuid():N}{TemporarySuffix}");
        try
        {
            await (writeFile ?? File.WriteAllBytesAsync)(temporary.FullName, bytes, cancellationToken);
            File.Move(temporary.FullName, path, overwrite: true);
        }
        catch (IOException)
        {
            // Another request wrote the same image a moment ago; theirs is as good as ours.
        }
        finally
        {
            // Gone after a successful move; left behind by a failed or cancelled write.
            TryDelete(temporary);
        }

        SweepExpired(folder, now);
        EnforceCap(folder, maxCacheBytes, now, keep: path);
    }

    /// <summary>
    /// Deletes the least recently used images (last read or written) until the folder is within
    /// <paramref name="maxBytes"/>. The image just written stays; it's at most <see cref="MaxBytes"/>. Temporary files
    /// younger than <see cref="AbandonedAfter"/> may still be being written, so they're left alone; older ones were
    /// abandoned and are deleted.
    /// </summary>
    internal static void EnforceCap(DirectoryInfo folder, long maxBytes, DateTime now, string? keep = null)
    {
        lock (CapLock)
        {
            var files = new List<FileInfo>();
            foreach (var file in folder.EnumerateFiles())
            {
                if (!file.Name.EndsWith(TemporarySuffix, StringComparison.Ordinal))
                {
                    files.Add(file);
                }
                else if (now - file.LastWriteTimeUtc >= AbandonedAfter)
                {
                    TryDelete(file);
                }
            }

            var total = files.Sum(file => file.Length);
            foreach (var file in files.OrderBy(LastUsed))
            {
                if (total <= maxBytes)
                {
                    break;
                }

                if (!string.Equals(file.FullName, keep, StringComparison.Ordinal))
                {
                    total -= file.Length;
                    TryDelete(file);
                }
            }
        }
    }

    private static DateTime LastUsed(FileInfo file) => file.LastAccessTimeUtc > file.LastWriteTimeUtc ? file.LastAccessTimeUtc : file.LastWriteTimeUtc;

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

/// <summary>Bootstrap setting <c>HomePort__ImageCacheMaxMegabytes</c>: the image cache's total size (default 500 MB).</summary>
internal sealed class HomepageImageOptions
{
    public int ImageCacheMaxMegabytes { get; set; } = 500;

    public long MaxCacheBytes => Math.Max(ImageCacheMaxMegabytes, 1) * 1024L * 1024L;
}
