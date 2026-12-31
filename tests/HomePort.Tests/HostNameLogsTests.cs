using System.Globalization;
using HomePort.Web.Hosting;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

/// <summary>The one Kestrel message that is shortened, and all the others, which aren't.</summary>
public sealed class HostNameLogsTests : IDisposable
{
    private const string Ended = "Connection processing ended abnormally.";

    private readonly Clock _time = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly LoggerFactory _inner;
    private readonly HostNameLogs _factory;

    public HostNameLogsTests()
    {
        _inner = new LoggerFactory([_logs]);
        _factory = new HostNameLogs(_inner, _time);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _inner.Dispose();
        _logs.Dispose();
    }

    [Fact]
    public void The_next_line_counts_what_came_in_between()
    {
        var kestrel = _factory.CreateLogger(HostNameLogs.Category);
        for (var i = 0; i < 4; i++)
        {
            LogEnded(kestrel, InvalidName());
        }

        Assert.StartsWith("Refused 1 request(s)", Assert.Single(_logs.Entries).Message, StringComparison.Ordinal);

        _time.Advance(HostNameLogs.Interval);
        LogEnded(kestrel, InvalidName());
        Assert.Equal(2, _logs.Entries.Count);
        Assert.StartsWith("Refused 4 request(s)", _logs.Entries[1].Message, StringComparison.Ordinal);
        Assert.All(_logs.Entries, entry => Assert.DoesNotContain("IdnMapping", entry.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void Everything_else_is_logged_in_full_every_time()
    {
        var kestrel = _factory.CreateLogger(HostNameLogs.Category);
        LogEnded(kestrel, Thrown(() => throw new ArgumentException("Another one.", "ascii")));
        LogEnded(kestrel, Thrown(() => throw new InvalidOperationException("Something else.")));
        LogEnded(kestrel, null);
        // The same failure anywhere else, or at another level, is somebody else's message.
        LogEnded(_factory.CreateLogger("Microsoft.AspNetCore.Server.Kestrel.Connections"), InvalidName());
#pragma warning disable CA1848, CA1873 // As Kestrel logs it.
        kestrel.LogError(0, InvalidName(), Ended);
#pragma warning restore CA1848, CA1873

        Assert.Equal(5, _logs.Entries.Count);
        Assert.All(_logs.Entries, entry => Assert.StartsWith(Ended, entry.Message, StringComparison.Ordinal));
        Assert.Contains("Another one.", _logs.Entries[0].Message, StringComparison.Ordinal);
    }

#pragma warning disable CA1848, CA1873 // As Kestrel logs it.
    private static void LogEnded(ILogger logger, Exception? exception) => logger.LogWarning(0, exception, Ended);
#pragma warning restore CA1848, CA1873

    private static Exception InvalidName() => Thrown(() => new IdnMapping().GetUnicode("xn--a.example.com"));

    private static Exception Thrown(Action action) => Record.Exception(action)!;

    private sealed class Clock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
