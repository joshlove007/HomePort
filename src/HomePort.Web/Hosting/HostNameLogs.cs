using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Hosting;

/// <summary>
/// Shorter log lines for requests with an invalid host name. ASP.NET Core refuses those itself and Kestrel logs each with a
/// stack trace; this makes it one line at most every <see cref="Interval"/>, with how many there were. Every other message,
/// Kestrel's own included, passes unchanged. It sits in front of all log providers, so the diagnostics' recent problems
/// (<see cref="AdminApi.RecentProblems"/>) get the same line.
/// </summary>
internal sealed partial class HostNameLogs(ILoggerFactory inner, TimeProvider time) : ILoggerFactory
{
    internal const string Category = "Microsoft.AspNetCore.Server.Kestrel";
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<LoggerFactory>();
        services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(provider =>
            new HostNameLogs(provider.GetRequiredService<LoggerFactory>(), provider.GetService<TimeProvider>() ?? TimeProvider.System)));
    }

    public ILogger CreateLogger(string categoryName) =>
        categoryName == Category ? new KestrelLogger(inner.CreateLogger(categoryName), time) : inner.CreateLogger(categoryName);

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose()
    {
        // The container made the inner factory and disposes it.
    }

    // Reading the name is the only thing Kestrel's callers use IdnMapping for. The message is the same for other failures.
    private static bool IsInvalidHostName(LogLevel level, Exception? exception) =>
        level == LogLevel.Warning && exception is ArgumentException && exception.StackTrace?.Contains("System.Globalization.IdnMapping.", StringComparison.Ordinal) == true;

    private sealed partial class KestrelLogger(ILogger inner, TimeProvider time) : ILogger
    {
        private readonly Lock _lock = new();
        private long? _logged;
        private int _count;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsInvalidHostName(logLevel, exception))
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
                return;
            }

            int count;
            lock (_lock)
            {
                _count++;
                if (_logged is { } last && time.GetElapsedTime(last) < Interval)
                {
                    return;
                }

                _logged = time.GetTimestamp();
                (count, _count) = (_count, 0);
            }

            LogInvalidHostName(inner, count);
        }

        [LoggerMessage(EventId = 5330, Level = LogLevel.Warning, Message = "Refused {Count} request(s) with an invalid host name (logged once every 10 minutes at most)")]
        private static partial void LogInvalidHostName(ILogger logger, int count);
    }
}
