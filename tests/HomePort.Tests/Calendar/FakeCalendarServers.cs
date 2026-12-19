using System.Net;
using System.Text;

namespace HomePort.Tests.Calendar;

/// <summary>
/// A stand-in for the servers behind iCal feeds (any host) and for Sonarr, Radarr and Lidarr's calendar route, with
/// synthetic data. Records every request, with whether it carried a cookie or credentials.
/// </summary>
internal sealed class FakeCalendarServers : HttpMessageHandler
{
    public const string ApiKey = Arr.FakeArr.ApiKey;

    /// <summary>What a feed URL (host and path, no query) answers.</summary>
    public Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Feeds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The calendar JSON each *arr host answers.</summary>
    public Dictionary<string, string> ArrCalendars { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Url, bool Cookie, string? Authorization)> Requests { get; } = [];

    public int Count(string part)
    {
        lock (Requests)
        {
            return Requests.Count(r => r.Url.Contains(part, StringComparison.Ordinal));
        }
    }

    public void Feed(string hostAndPath, string body) => Feeds[hostAndPath] = _ => Text(body);

    public static HttpResponseMessage Text(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/calendar") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        lock (Requests)
        {
            Requests.Add(($"{uri.Host}{uri.PathAndQuery}", request.Headers.Contains("Cookie"), request.Headers.Authorization?.ToString()));
        }

        if (ArrCalendars.TryGetValue(uri.Host, out var calendar))
        {
            var key = request.Headers.TryGetValues("X-Api-Key", out var values) ? values.Single() : null;
            return Task.FromResult(key != ApiKey ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : uri.AbsolutePath.EndsWith("/calendar", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(calendar, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        return Task.FromResult(Feeds.TryGetValue(uri.Host + uri.AbsolutePath, out var answer) ? answer(request) : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>
    /// A body that starts and then never ends: each read after the first waits until it's cancelled. <see cref="Stalled"/>
    /// completes once a read is waiting, <see cref="GaveUp"/> once the reader cancelled it.
    /// </summary>
    public sealed class StallingStream : Stream
    {
        private bool _started;

        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource GaveUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The token the stalled read waits on, once <see cref="Stalled"/> has completed.</summary>
        public CancellationToken StalledOn { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                return Encoding.ASCII.GetBytes("BEGIN:VCALENDAR\r\n", buffer.Span);
            }

            StalledOn = cancellationToken;
            Stalled.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                GaveUp.TrySetResult();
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
    /// <summary>A body of <paramref name="bytes"/> bytes without a Content-Length, sent in pieces.</summary>
    public sealed class EndlessContent(long bytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = Encoding.ASCII.GetBytes(new string('X', 8192));
            for (long sent = 0; sent < bytes; sent += chunk.Length)
            {
                await stream.WriteAsync(chunk);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
