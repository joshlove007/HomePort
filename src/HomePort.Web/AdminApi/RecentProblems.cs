namespace HomePort.Web.AdminApi;

/// <summary>
/// The last <see cref="Capacity"/> warnings and errors HomePort logged, for the diagnostics bundle. Only what is safe
/// by construction: the message template (never its values, which can hold names or addresses), the event id, the
/// category and the exception's type. Kept in memory; gone on restart.
/// </summary>
internal sealed class RecentProblems(TimeProvider time) : ILoggerProvider
{
    public const int Capacity = 50;

    private readonly Queue<Problem> _problems = new();
    private readonly Lock _lock = new();

    /// <summary>One logged problem. <see cref="Message"/> is the template, with its placeholders unfilled.</summary>
    internal sealed record Problem(DateTime Time, string Level, string Category, int EventId, string? EventName, string Message, string? Exception);

    public IReadOnlyList<Problem> Snapshot()
    {
        lock (_lock)
        {
            return [.. _problems.Reverse()];
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private void Add(Problem problem)
    {
        lock (_lock)
        {
            _problems.Enqueue(problem);
            while (_problems.Count > Capacity)
            {
                _problems.Dequeue();
            }
        }
    }

    private sealed class Logger(RecentProblems owner, string category) : ILogger
    {
        private static readonly string[] FixedTemplates = ["HomePort.", "Microsoft.", "System.", "Yarp."];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            // Structured logging keeps the template as "{OriginalFormat}"; without one there's nothing safe to show. Only
            // HomePort's and the platform's own categories, whose templates are fixed text; another library could log a
            // message it built from values.
            var template = state is IReadOnlyList<KeyValuePair<string, object?>> values && FixedTemplates.Any(prefix => category.StartsWith(prefix, StringComparison.Ordinal))
                ? values.FirstOrDefault(pair => pair.Key == "{OriginalFormat}").Value as string
                : null;
            owner.Add(new Problem(owner.Now, logLevel.ToString(), category, eventId.Id, eventId.Name,
                template ?? "(no message template)", exception?.GetType().FullName));
        }
    }
}
