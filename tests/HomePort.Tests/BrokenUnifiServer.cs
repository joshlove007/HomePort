using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

/// <summary>
/// A classic UniFi controller on a real local port (Kestrel) whose health answer is broken in a chosen way, so it goes
/// through HomePort's real HTTP handler, decompression included. Bodies: <c>gzip</c> and <c>br</c> are junk under
/// that Content-Encoding, <c>duplicate</c> is JSON with repeated keys, <c>stall</c> sends the headers and then hangs.
/// </summary>
internal sealed class BrokenUnifiServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _body;
    private int _healthCalls;

    private BrokenUnifiServer(string body)
    {
        _body = body;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapGet("/", () => Results.Redirect("/manage"));
        _app.MapGet("/manage", () => "UniFi");
        _app.MapPost("/api/login", (HttpContext http) =>
        {
            http.Response.Headers.Append("Set-Cookie", "unifises=broken-server-session; Path=/");
            return Results.Text("""{"meta":{"rc":"ok"},"data":[]}""", "application/json");
        });
        _app.MapGet("/api/s/default/stat/health", WriteHealthAsync);
    }

    public int HealthCalls => _healthCalls;

    /// <summary>Completes once a <c>stall</c> answer has sent its headers and part of its body.</summary>
    public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the client gave up on a stalled answer (closed the request).</summary>
    public TaskCompletionSource StallAborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Url => _app.Urls.First();

    public static async Task<BrokenUnifiServer> StartAsync(string body)
    {
        var server = new BrokenUnifiServer(body);
        await server._app.StartAsync(TestContext.Current.CancellationToken);
        return server;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private async Task WriteHealthAsync(HttpContext http)
    {
        Interlocked.Increment(ref _healthCalls);
        http.Response.ContentType = "application/json";
        if (_body == "stall")
        {
            // Headers and the start of a body, then nothing until the client gives up.
            http.Response.ContentLength = 1000;
            await http.Response.Body.WriteAsync("{\"meta\":"u8.ToArray());
            await http.Response.Body.FlushAsync();
            Stalled.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, http.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                StallAborted.TrySetResult();
            }

            return;
        }

        byte[] bytes = _body switch
        {
            "gzip" => [0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xff, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09],
            "br" => [0xff, 0xff, 0xff, 0xff, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05],
            _ => """{"meta":{"rc":"ok"},"data":[{"subsystem":"wan","status":"ok","status":"error","num_sta":1,"num_sta":2}],"data":[]}"""u8.ToArray(),
        };
        if (_body is "gzip" or "br")
        {
            http.Response.Headers.ContentEncoding = _body;
        }

        await http.Response.Body.WriteAsync(bytes);
    }
}
