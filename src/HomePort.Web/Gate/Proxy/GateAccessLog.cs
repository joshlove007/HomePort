using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Http.Features;

namespace HomePort.Web.Gate.Proxy;

/// <summary>One request through the built-in gate, as <see cref="GateAccessLog"/> writes it.</summary>
internal sealed record GateAccessEntry(
    DateTimeOffset Time, string Host, string Method, string Path, int Status, long Bytes, long DurationMs, string? Client, bool Lan, string User, int App)
{
    /// <summary>A forward-auth check for another proxy, not a request the gate passed on.</summary>
    public bool Check { get; init; }

    /// <summary>When <see cref="Client"/> is unknown: who connected instead, which is not the visitor, and why it doesn't count as one.</summary>
    public Https.SeenVisitor? PassedOnBy { get; init; }
}

/// <summary>
/// The gate's access log (docs/gate.md "Access log"), on with <c>HomePort__GateAccessLog=true</c>: one JSON line per
/// request on a gated host (or under a path-mode app's prefix) on standard output, where <c>docker logs</c> finds it.
/// Only time, host, method, the path without its query string, status, bytes sent, duration, client address, whether
/// it counts as the LAN, the user name (or <c>guest</c>) and the app's id; never cookies, query strings or other
/// headers. Lines are queued and written by one background task, so a request never waits for the console; when the
/// queue is full, lines are dropped and counted. What's queued when HomePort stops is still written, within
/// <see cref="StopWithin"/>. Nothing goes to the database.
/// </summary>
internal sealed partial class GateAccessLog(HomePortOptions options, TimeProvider time, ILogger<GateAccessLog> logger) : BackgroundService
{
    public const int MaxQueued = 10_000;
    private const int BatchSize = 1_000;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>How long a stop waits for standard output to take what's queued: the apps behind the gate are waiting for the next start.</summary>
    public static readonly TimeSpan StopWithin = TimeSpan.FromSeconds(2);

    public const string Guest = "guest";

    private const string LoggedItem = "homeport:gate-access-logged";

    private const int MaxHost = 255;
    private const int MaxMethod = 20;
    private const int MaxPath = 2000;
    private const int MaxUser = 255;

    // Wait mode with TryWrite: a full queue makes TryWrite return false (DropWrite would say true and drop silently), so drops are counted.
    private readonly Channel<GateAccessEntry> _queue = Channel.CreateBounded<GateAccessEntry>(
        new BoundedChannelOptions(MaxQueued) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    private long _dropped;
    private int _writing;
    private readonly TaskCompletionSource _givenUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Enabled => options.GateAccessLog;

    /// <summary>Where the lines go: standard output (tests swap it).</summary>
    internal TextWriter Output { get; set; } = Console.Out;

    /// <summary>
    /// Starts measuring a request the gate handles: counts the bytes of the response body. Returns null while the log is
    /// off; otherwise <see cref="Finish"/> must run once the request is done.
    /// </summary>
    public Measure? Start(HttpContext http)
    {
        if (!Enabled || IsLogged(http))
        {
            return null;
        }

        var body = http.Features.Get<IHttpResponseBodyFeature>()!;
        var counter = new CountingBody(body);
        http.Features.Set<IHttpResponseBodyFeature>(counter);
        return new Measure(body, counter, time.GetUtcNow(), Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Puts the response body back as it was and queues the line for a request <see cref="Start"/> measured. One that
    /// <paramref name="failed"/> before answering is written once its error page has gone out, with that status and the
    /// path that was asked for.
    /// </summary>
    public void Finish(HttpContext http, GateRoute route, Measure measure, IReadOnlyList<System.Net.IPNetwork> trustedProxies, bool failed)
    {
        http.Features.Set(measure.Body);
        var request = http.Request;
        var client = GateRules.ClientAddress(http);
        var entry = new GateAccessEntry(
            measure.Started,
            Cut(request.Host.Value ?? string.Empty, MaxHost),
            Cut(request.Method, MaxMethod),
            Cut((request.PathBase + request.Path).Value ?? "/", MaxPath),
            http.Response.StatusCode,
            measure.Counter.Bytes,
            (long)Stopwatch.GetElapsedTime(measure.Timestamp).TotalMilliseconds,
            client is null ? null : (client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client).ToString(),
            GateRules.IsLan(route, http, trustedProxies),
            Cut(GateMiddleware.UserName(http) ?? Guest, MaxUser),
            route.Id) { PassedOnBy = PassedOnBy(http, client) };
        if (failed && !http.Response.HasStarted)
        {
            // The error page is still to come (HomePort's, on another path): write the line once it has gone out, with
            // its status, and keep the error page's pass from writing a second one.
            http.Items[LoggedItem] = true;
            http.Response.OnCompleted(() =>
            {
                Queue(entry with
                {
                    Status = http.Response.StatusCode,
                    Bytes = http.Response.ContentLength ?? 0,
                    DurationMs = (long)Stopwatch.GetElapsedTime(measure.Timestamp).TotalMilliseconds,
                });
                return Task.CompletedTask;
            });
            return;
        }

        Queue(entry);
    }

    /// <summary>A request whose line is already taken care of (a failed one, written when its error page has gone out).</summary>
    public static bool IsLogged(HttpContext http) => http.Items.ContainsKey(LoggedItem);

    /// <summary>
    /// The line for a forward-auth check by one app's rules, once it's answered: the page and method the proxy named,
    /// and HomePort's answer. <paramref name="user"/> is who was signed in, when the check got that far.
    /// </summary>
    public void Check(HttpContext http, GateRoute route, string? path, string? user, IReadOnlyList<System.Net.IPNetwork> trustedProxies, long started)
    {
        var headers = http.Request.Headers;
        var method = headers["X-Forwarded-Method"].FirstOrDefault() ?? http.Request.Method;
        var client = GateRules.ClientAddress(http);
        Queue(new GateAccessEntry(
            time.GetUtcNow(), Cut(route.Host, MaxHost), Cut(method, MaxMethod), Cut(path ?? string.Empty, MaxPath), http.Response.StatusCode, 0,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            client is null ? null : (client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client).ToString(),
            GateRules.IsLan(route, http, trustedProxies), Cut(user ?? Guest, MaxUser), route.Id) { Check = true, PassedOnBy = PassedOnBy(http, client) });
    }

    private static Https.SeenVisitor? PassedOnBy(HttpContext http, System.Net.IPAddress? client) => client is null ? Https.EdgeRequests.Describe(http) : null;

    private void Queue(GateAccessEntry entry)
    {
        if (!_queue.Writer.TryWrite(entry))
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>
    /// The line for <paramref name="entry"/>: compact JSON whose strings are escaped (control characters and anything
    /// outside ASCII included), so a host, path or name can never start a line of its own.
    /// </summary>
    internal static string Format(GateAccessEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("time", entry.Time.UtcDateTime);
            json.WriteString("host", entry.Host);
            json.WriteString("method", entry.Method);
            json.WriteString("path", entry.Path);
            json.WriteNumber("status", entry.Status);
            json.WriteNumber("bytes", entry.Bytes);
            json.WriteNumber("durationMs", entry.DurationMs);
            json.WriteString("client", entry.Client);
            if (entry.PassedOnBy is { Peer: { } peer } from)
            {
                json.WriteString("passedOnBy", peer);
                json.WriteString("clientUnknown", from.Why?.ToString());
            }

            json.WriteBoolean("lan", entry.Lan);
            json.WriteString("user", entry.User);
            json.WriteNumber("app", entry.App);
            if (entry.Check)
            {
                json.WriteBoolean("forwardAuth", true);
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Enabled)
        {
            // Writing to the console blocks its thread. The host waits for this method too, so it ends when the stop gives up.
            await Task.WhenAny(Task.Run(() => WriteAsync(stoppingToken), CancellationToken.None), _givenUp.Task);
        }
    }

    private async Task WriteAsync(CancellationToken stoppingToken)
    {
        var reader = _queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                try
                {
                    await WriteBatchAsync(reader, stoppingToken);
                }
                catch (Exception exception)
                {
                    // Standard output is gone or full. Lines queue up meanwhile, and what doesn't fit is counted as dropped.
                    LogWriteFailed(logger, exception.GetType().Name);
                    await Task.Delay(RetryAfter, time, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // HomePort is stopping, and the web server already has: no more lines come in.
        }

        // Writing to the console blocks, and a cancelled wait can go on right inside StopAsync, which must be able to give up.
        await Task.Yield();
        try
        {
            while (!_givenUp.Task.IsCompleted && reader.Count > 0)
            {
                await WriteBatchAsync(reader, stoppingToken);
            }
        }
        catch (Exception exception)
        {
            LogWriteFailedAtStop(logger, exception.GetType().Name);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StopWithin);
        await base.StopAsync(limit.Token);
        _givenUp.TrySetResult();
        if (_queue.Reader.Count + Volatile.Read(ref _writing) + Interlocked.Exchange(ref _dropped, 0) is > 0 and var lost)
        {
            LogLost(logger, lost);
        }
    }

    private async Task WriteBatchAsync(ChannelReader<GateAccessEntry> reader, CancellationToken stoppingToken)
    {
        // A batch at a time, so a queue that never empties still gets flushed and its drops reported.
        var output = Output;
        for (var written = 0; !_givenUp.Task.IsCompleted && written < BatchSize && reader.TryRead(out var entry); written++)
        {
            // Not cancelled by a stop: the line would be lost halfway.
            Volatile.Write(ref _writing, 1);
            try
            {
                await output.WriteLineAsync(Format(entry).AsMemory(), CancellationToken.None);
            }
            catch
            {
                Interlocked.Increment(ref _dropped);
                throw;
            }
            finally
            {
                Volatile.Write(ref _writing, 0);
            }
        }

        await output.FlushAsync(CancellationToken.None);
        // A stop says in one line what was lost in all.
        if (!stoppingToken.IsCancellationRequested && Interlocked.Exchange(ref _dropped, 0) is > 0 and var dropped)
        {
            LogDropped(logger, dropped);
        }
    }

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];

    [LoggerMessage(EventId = 920, Level = LogLevel.Warning, Message = "The gate's access log dropped {Count} line(s): standard output couldn't keep up")]
    private static partial void LogDropped(ILogger logger, long count);

    [LoggerMessage(EventId = 915, Level = LogLevel.Warning, Message = "The gate's access log couldn't write to standard output ({Reason}); trying again in a minute")]
    private static partial void LogWriteFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 916, Level = LogLevel.Warning, Message = "The gate's access log couldn't write to standard output ({Reason}) while HomePort was stopping")]
    private static partial void LogWriteFailedAtStop(ILogger logger, string reason);

    [LoggerMessage(EventId = 917, Level = LogLevel.Warning, Message = "The gate's access log lost {Count} line(s) when HomePort stopped: standard output couldn't keep up")]
    private static partial void LogLost(ILogger logger, long count);

    /// <summary>A request being measured: the original response body, the counter in its place, when it started.</summary>
    internal sealed record Measure(IHttpResponseBodyFeature Body, CountingBody Counter, DateTimeOffset Started, long Timestamp);

    /// <summary>The response body as it was, counting the bytes written through its stream, its pipe or a file sent.</summary>
    internal sealed class CountingBody(IHttpResponseBodyFeature inner) : IHttpResponseBodyFeature
    {
        private long _bytes;
        private Stream? _stream;
        private PipeWriter? _writer;

        public long Bytes => Interlocked.Read(ref _bytes);

        public Stream Stream => _stream ??= new CountingStream(inner.Stream, this);

        public PipeWriter Writer => _writer ??= new CountingWriter(inner.Writer, this);

        public void DisableBuffering() => inner.DisableBuffering();

        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

        public Task CompleteAsync() => inner.CompleteAsync();

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        {
            Add(count ?? Math.Max(0, new FileInfo(path).Length - offset));
            return inner.SendFileAsync(path, offset, count, cancellationToken);
        }

        private void Add(long bytes) => Interlocked.Add(ref _bytes, bytes);

        private sealed class CountingWriter(PipeWriter inner, CountingBody counter) : PipeWriter
        {
            public override void Advance(int bytes)
            {
                inner.Advance(bytes);
                counter.Add(bytes);
            }

            public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

            public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

            public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);

            public override void CancelPendingFlush() => inner.CancelPendingFlush();

            public override void Complete(Exception? exception = null) => inner.Complete(exception);

            public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
        }

        private sealed class CountingStream(Stream inner, CountingBody counter) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Write(byte[] buffer, int offset, int count)
            {
                inner.Write(buffer, offset, count);
                counter.Add(count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                inner.Write(buffer);
                counter.Add(buffer.Length);
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await inner.WriteAsync(buffer, cancellationToken);
                counter.Add(buffer.Length);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override void Flush() => inner.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}