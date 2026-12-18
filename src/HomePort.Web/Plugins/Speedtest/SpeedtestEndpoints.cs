using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace HomePort.Web.Plugins.Speedtest;

/// <summary>
/// The server side of the in-browser speed test (docs/spec/plugins.md, "SpeedTest"): random bytes to download, a sink
/// to upload into and ping, the caller's address, and the caller's results. All of it needs
/// <see cref="SpeedtestAccess"/>; the bandwidth endpoints and the results POST also need speedtest.js's header, and the POST
/// HomePort's own origin.
/// </summary>
internal static class SpeedtestEndpoints
{
    public const string BasePath = "/api/plugins/speedtest";

    public const int ChunkBytes = 1024 * 1024;
    public const int DefaultChunks = 4;
    public const int MaxChunks = 100;

    /// <summary>Largest upload body accepted; the client sends 4 MiB at a time.</summary>
    public const int MaxUploadBytes = 8 * 1024 * 1024;

    public const string NoCache = "no-store, no-cache, must-revalidate, max-age=0, no-transform";

    private const int BlockBytes = 64 * 1024;

    public static void MapSpeedtestEndpoints(this IEndpointRouteBuilder app)
    {
        var speedtest = app.MapGroup(BasePath).RequireSpeedtestAccess();
        speedtest.MapGet("/garbage", GarbageAsync).RequireSpeedtestClient();
        speedtest.MapMethods("/empty", [HttpMethods.Get, HttpMethods.Post], EmptyAsync)
            .RequireSpeedtestClient()
            .WithMetadata(new RequestSizeLimitAttribute(MaxUploadBytes));
        speedtest.MapGet("/ip", Ip);
        speedtest.MapGet("/results", ResultsAsync);
        speedtest.MapPost("/results", SaveResultAsync)
            .RequireSpeedtestClient()
            .AddEndpointFilter((context, next) => CompatFormKey.IsSameOrigin(context.HttpContext.Request)
                ? next(context)
                : ValueTask.FromResult<object?>(Results.StatusCode(StatusCodes.Status403Forbidden)))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    /// <summary><c>ckSize</c> chunks of 1 MiB: 4 when missing or not a positive number, at most 100.</summary>
    internal static int ChunkCount(string? ckSize) =>
        int.TryParse(ckSize, NumberStyles.None, CultureInfo.InvariantCulture, out var chunks) && chunks > 0
            ? Math.Min(chunks, MaxChunks)
            : DefaultChunks;

    /// <summary>
    /// Streams fresh random bytes, which no proxy or browser can compress, as they're made: nothing is buffered and
    /// nothing is compressed, or the client would measure the server instead of the link.
    /// </summary>
    private static async Task GarbageAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var total = (long)ChunkCount(http.Request.Query["ckSize"]) * ChunkBytes;
        var response = http.Response;
        SetNoCache(response);
        response.ContentType = "application/octet-stream";
        response.ContentLength = total;
        response.Headers.ContentDisposition = "attachment; filename=random.dat";
        // nginx buffers proxied responses unless told not to.
        response.Headers["X-Accel-Buffering"] = "no";
        if (http.Features.Get<IHttpsCompressionFeature>() is { } compression)
        {
            compression.Mode = HttpsCompressionMode.DoNotCompress;
        }

        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var buffer = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            for (var sent = 0L; sent < total; sent += BlockBytes)
            {
                RandomNumberGenerator.Fill(buffer.AsSpan(0, BlockBytes));
                await response.Body.WriteAsync(buffer.AsMemory(0, BlockBytes), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client stops downloads when its time is up.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Ping target and upload sink: reads and drops the body, answers an empty 200.</summary>
    private static async Task<IResult> EmptyAsync(HttpContext http, CancellationToken cancellationToken)
    {
        SetNoCache(http.Response);
        if (http.Request.ContentLength > MaxUploadBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            long received = 0;
            int read;
            while ((read = await http.Request.Body.ReadAsync(buffer.AsMemory(0, BlockBytes), cancellationToken)) > 0)
            {
                // Checked here as well because not every server enforces the endpoint's request size limit.
                received += read;
                if (received > MaxUploadBytes)
                {
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }
            }
        }
        catch (BadHttpRequestException error)
        {
            return Results.StatusCode(error.StatusCode);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Results.Ok();
    }

    private static IResult Ip(HttpContext http)
    {
        SetNoCache(http.Response);
        return Results.Text(SpeedtestClient.Describe(http.Connection.RemoteIpAddress), "text/plain", Encoding.UTF8);
    }

    private static async Task<IResult> ResultsAsync(HttpContext http, HomePortDb db)
    {
        SetNoCache(http.Response);
        return Results.Ok(await SpeedtestHistory.ForUserAsync(db, CurrentUser.From(http).Id!.Value, 20, http.RequestAborted));
    }

    private static async Task<IResult> SaveResultAsync(SpeedtestRun run, HttpContext http, HomePortDb db, TimeProvider time)
    {
        SetNoCache(http.Response);
        if (!run.IsValid)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "The result is out of range.");
        }

        var caller = CurrentUser.From(http);
        if (caller.SessionId is not { } sessionId)
        {
            return Results.Unauthorized();
        }

        var now = time.GetUtcNow().UtcDateTime;
        var result = new SpeedtestResult
        {
            Time = now,
            UserId = caller.Id,
            Username = caller.Username,
            ClientNetwork = SpeedtestClient.Network(http.Connection.RemoteIpAddress),
            DownloadMbps = SpeedtestHistory.Round(run.DownloadMbps),
            UploadMbps = SpeedtestHistory.Round(run.UploadMbps),
            PingMs = SpeedtestHistory.Round(run.PingMs),
            JitterMs = SpeedtestHistory.Round(run.JitterMs),
        };
        if (!await SpeedtestHistory.AddAsync(db, result, sessionId, now, http.RequestAborted))
        {
            return Results.Unauthorized();
        }

        return Results.Json(SpeedtestHistoryRow.From(result), statusCode: StatusCodes.Status201Created);
    }

    private static void SetNoCache(HttpResponse response)
    {
        response.Headers.CacheControl = NoCache;
        response.Headers.Pragma = "no-cache";
    }
}
