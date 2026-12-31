using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Gate;

/// <summary>
/// A stand-in app that streams: WebSockets, server-sent events, a long poll, a file with ranges, downloads and uploads
/// that count their bytes, and a gRPC-style call. A real Kestrel server on two loopback ports: <see cref="Url"/> is plain
/// HTTP/1.1, <see cref="SecureUrl"/> HTTPS with HTTP/2 and a self-signed certificate. Tests name each request with
/// <c>?id=</c> and steer it through <see cref="Call"/>, so nothing depends on timing.
/// </summary>
public sealed class StreamingBackend : IAsyncDisposable
{
    public const string File = "0123456789abcdefghij";

    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentDictionary<string, StreamingCall> _calls = new();

    private StreamingBackend(WebApplication app, X509Certificate2 certificate) => (_app, _certificate) = (app, certificate);

    public string Url => _app.Urls.Single(url => url.StartsWith("http:", StringComparison.Ordinal)).TrimEnd('/') + "/";

    public string SecureUrl => _app.Urls.Single(url => url.StartsWith("https:", StringComparison.Ordinal)).TrimEnd('/') + "/";

    /// <summary>The request a test sends with <c>?id=<paramref name="id"/></c>, before or after it arrives.</summary>
    public StreamingCall Call(string id) => _calls.GetOrAdd(id, _ => new StreamingCall());

    public static async Task<StreamingBackend> StartAsync()
    {
        var certificate = SelfSigned();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0);
            kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.UseHttps(certificate);
            });
        });
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var backend = new StreamingBackend(app, certificate);
        app.UseWebSockets();
        app.Run(backend.AnswerAsync);
        await app.StartAsync();
        return backend;
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var call = Call(context.Request.Query["id"].ToString());
        call.Protocol = context.Request.Protocol;
        call.Headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        call.Arrived.TrySetResult();
        try
        {
            switch (context.Request.Path.Value)
            {
                case "/ws":
                    await SocketAsync(context, call);
                    break;
                case "/events":
                    context.Response.ContentType = "text/event-stream";
                    await foreach (var data in call.ToSend.Reader.ReadAllAsync(context.RequestAborted))
                    {
                        await context.Response.WriteAsync($"data: {data}\n\n", context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                    }

                    break;
                case "/poll":
                    // Nothing at all, headers included, until there's news.
                    await context.Response.WriteAsync(await call.ToSend.Reader.ReadAsync(context.RequestAborted), context.RequestAborted);
                    break;
                case "/file":
                    await Results.Bytes(Encoding.ASCII.GetBytes(File), "application/octet-stream", enableRangeProcessing: true,
                        entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"f1\"")).ExecuteAsync(context);
                    break;
                case "/download":
                    await DownloadAsync(context, call);
                    break;
                case "/broken":
                    // Dies halfway through its answer.
                    await context.Response.WriteAsync("half", context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    await call.ToSend.Reader.ReadAsync(context.RequestAborted);
                    context.Abort();
                    break;
                case "/upload":
                    await UploadAsync(context, call);
                    break;
                case "/grpc":
                    context.Response.ContentType = "application/grpc";
                    context.Response.DeclareTrailer("grpc-status");
                    var buffer = new byte[1024];
                    int read;
                    while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
                    {
                        await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                    }

                    context.Response.AppendTrailer("grpc-status", "0");
                    break;
                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    break;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or WebSocketException or Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            // The other side went away: what the tests wait for.
            call.Gone.TrySetResult();
        }
    }

    /// <summary>
    /// Echoes each message as it came, whole or in parts. Text <c>close</c> makes the app close first (4001 "app is done").
    /// When the browser closes first, <see cref="StreamingCall.Closed"/> gets its code and reason.
    /// </summary>
    private static async Task SocketAsync(HttpContext context, StreamingCall call)
    {
        var protocol = context.WebSockets.WebSocketRequestedProtocols.Contains("chat.v2") ? "chat.v2" : null;
        using var socket = await context.WebSockets.AcceptWebSocketAsync(protocol);
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, context.RequestAborted);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                call.Closed.TrySetResult((received.CloseStatus, received.CloseStatusDescription));
                if (socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, context.RequestAborted);
                }

                return;
            }

            if (received.MessageType == WebSocketMessageType.Text && buffer.AsSpan(0, received.Count).SequenceEqual("close"u8))
            {
                await socket.CloseOutputAsync((WebSocketCloseStatus)4001, "app is done", context.RequestAborted);
                continue;
            }

            await socket.SendAsync(buffer.AsMemory(0, received.Count), received.MessageType, received.EndOfMessage, context.RequestAborted);
        }
    }

    private static async Task DownloadAsync(HttpContext context, StreamingCall call)
    {
        var chunk = new byte[64 * 1024];
        for (var left = long.Parse(context.Request.Query["bytes"].ToString(), System.Globalization.CultureInfo.InvariantCulture); left > 0; left -= chunk.Length)
        {
            await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
            call.AddBytes(chunk.Length);
        }
    }

    private static async Task UploadAsync(HttpContext context, StreamingCall call)
    {
        context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
        {
            call.AddBytes(read);
            call.FirstBytes.TrySetResult();
        }

        await context.Response.WriteAsync(call.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture), context.RequestAborted);
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows' TLS needs a key it can find again, which a PFX round trip gives it.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _certificate.Dispose();
    }
}

/// <summary>One request at the <see cref="StreamingBackend"/>: what the app saw, and what it should send.</summary>
public sealed class StreamingCall
{
    private long _bytes;

    /// <summary>Each item is sent as soon as it's written here.</summary>
    public Channel<string> ToSend { get; } = Channel.CreateUnbounded<string>();

    public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The app noticed that the caller went away.</summary>
    public TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource FirstBytes { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The code and reason a browser closed its WebSocket with.</summary>
    public TaskCompletionSource<(WebSocketCloseStatus? Code, string? Reason)> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string? Protocol { get; set; }

    public IReadOnlyDictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();

    /// <summary>Body bytes the app has sent or received so far.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    public void AddBytes(int count) => Interlocked.Add(ref _bytes, count);
}
