using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Gate;

/// <summary>
/// A stand-in app behind the gate: a real Kestrel server on a loopback port that answers every path with what it
/// received (method, path, query, headers) as JSON, echoes WebSocket messages on <c>/ws</c>, counts the bytes posted to
/// <c>/upload</c>, and sets
/// <c>Cache-Control: public</c> unless the path is <c>/no-store</c>, and <c>Vary: Accept-Encoding</c> (or the <c>vary</c> query value).
/// Tests can add response headers (<c>h=Name:Value</c>, repeatable) pick the status (<c>status=302</c>) and answer a short page of a content type (<c>type=text/html</c>).
/// </summary>
public sealed class GateBackend : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly UploadWatch _uploads;

    private GateBackend(WebApplication app, string url, UploadWatch uploads)
    {
        _app = app;
        Url = url;
        _uploads = uploads;
    }

    /// <summary>Completes when the next <c>/upload</c> request's first body bytes arrive here.</summary>
    public Task NextUploadStarted() => _uploads.Next();

    /// <summary>For example <c>http://127.0.0.1:51234/</c>.</summary>
    public string Url { get; }

    public static async Task<GateBackend> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var uploads = new UploadWatch();
        app.UseWebSockets();
        app.Run(async context =>
        {
            if (context.Request.Path == "/ws")
            {
                await EchoAsync(context);
                return;
            }

            if (context.Request.Path == "/upload")
            {
                await CountAsync(context, uploads);
                return;
            }

            // Response headers (h=Name:Value, repeatable) and a status code a test asks for; 304 answers have no body.
            foreach (var header in context.Request.Query["h"])
            {
                var parts = (header ?? string.Empty).Split(':', 2);
                context.Response.Headers.Append(parts[0], parts.Length > 1 ? parts[1] : string.Empty);
            }

            if (int.TryParse(context.Request.Query["status"], out var status))
            {
                context.Response.StatusCode = status;
                if (status == StatusCodes.Status304NotModified)
                {
                    return;
                }
            }

            if (context.Request.Query["type"] is { Count: > 0 } type)
            {
                context.Response.ContentType = type.ToString();
                await context.Response.WriteAsync("<p>page</p>");
                return;
            }

            context.Response.Headers.CacheControl = context.Request.Path == "/no-store" ? "no-store" : "public, max-age=600";
            context.Response.Headers.Vary = context.Request.Query["vary"] is { Count: > 0 } vary ? vary.ToString() : "Accept-Encoding";
            await context.Response.WriteAsJsonAsync(new Dictionary<string, object?>
            {
                ["method"] = context.Request.Method,
                ["path"] = context.Request.Path.Value,
                // Exactly as it arrived.
                ["target"] = context.Features.Get<IHttpRequestFeature>()!.RawTarget,
                ["query"] = context.Request.QueryString.Value,
                ["headers"] = context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()),
            });
        });
        await app.StartAsync();
        return new GateBackend(app, app.Urls.First().TrimEnd('/') + "/", uploads);
    }

    /// <summary>Reads the whole body (no size limit of its own) and answers how many bytes arrived.</summary>
    private static async Task CountAsync(HttpContext context, UploadWatch uploads)
    {
        context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
        {
            if (total == 0)
            {
                uploads.Started();
            }

            total += read;
        }

        await context.Response.WriteAsJsonAsync(new Dictionary<string, object?> { ["bytes"] = total });
    }

    private static async Task EchoAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var buffer = new byte[4096];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, context.RequestAborted);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, context.RequestAborted);
                return;
            }

            await socket.SendAsync(buffer.AsMemory(0, received.Count), received.MessageType, received.EndOfMessage, context.RequestAborted);
        }
    }

    private sealed class UploadWatch
    {
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Next()
        {
            _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _next.Task;
        }

        public void Started() => _next.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
