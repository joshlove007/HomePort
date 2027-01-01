using HomePort.Web.Gate.Proxy;
using HomePort.Web.Https;

namespace HomePort.Web.Hosting;

/// <summary>
/// Keeps a stop short: an update or a restart makes every app behind the gate unreachable until the new process answers, and
/// .NET alone waits up to 30 seconds for a WebSocket or an event stream that never ends by itself. Those end right away
/// (browsers connect again by themselves), ordinary requests get <see cref="Requests"/>, and what was cut off gets
/// <see cref="Handlers"/> to finish what it's doing, such as a write. The web server stops first, so the background services
/// still get the rest of .NET's own 30 seconds to put away what they hold. HomePort's own pages need nothing here:
/// SignalR ends the live ones as soon as the stop begins, and the chat's event stream ends itself (ChatEndpoints).
/// </summary>
internal static partial class QuickStop
{
    /// <summary>How long an ordinary request, an upload or a download may still take.</summary>
    public static readonly TimeSpan Requests = TimeSpan.FromSeconds(5);

    /// <summary>How long a request whose connection was cut may take to notice. Together under the 10 seconds Docker gives a container by default.</summary>
    public static readonly TimeSpan Handlers = TimeSpan.FromSeconds(2);

    // Until the port is closed a browser can still come back, so the gate is asked more than once.
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(200);

    public static void UseQuickStop(this WebApplication app)
    {
        var gate = app.Services.GetRequiredService<GateConnections>();
        var connections = app.Services.GetRequiredService<OpenConnections>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(QuickStop));
        var stopped = app.Lifetime.ApplicationStopped;
        // Not awaited: the host goes on stopping meanwhile, and waits for the connections itself.
        app.Lifetime.ApplicationStopping.Register(() => _ = Task.Run(() => EndAsync(gate, connections, logger, stopped), CancellationToken.None));
    }

    private static async Task EndAsync(GateConnections gate, OpenConnections connections, ILogger logger, CancellationToken stopped)
    {
        // The real clock, whatever the app's own one says.
        var started = TimeProvider.System.GetTimestamp();
        try
        {
            while (TimeProvider.System.GetElapsedTime(started) < Requests)
            {
                gate.EndLasting();
                await Task.Delay(Look, stopped);
            }

            if (connections.EndAll() is > 0 and var cut)
            {
                LogCut(logger, cut, (int)Requests.TotalSeconds);
            }

            await Task.Delay(Handlers, stopped);
            connections.Leave();
        }
        catch (OperationCanceledException)
        {
            // Everything was done sooner.
        }
    }

    [LoggerMessage(EventId = 320, Level = LogLevel.Information, Message = "Stopping: cut off {Count} connections that were still busy after {Seconds} seconds")]
    private static partial void LogCut(ILogger logger, int count, int seconds);
}
