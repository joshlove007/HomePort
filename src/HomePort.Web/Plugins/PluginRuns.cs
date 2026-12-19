namespace HomePort.Web.Plugins;

/// <summary>One run at a time per plugin, whoever starts it (the schedule, an admin, the compat route).</summary>
internal sealed class PluginRuns
{
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>A handle to dispose when the run ends, or null when one is running already.</summary>
    public IDisposable? TryStart(string plugin)
    {
        lock (_lock)
        {
            return _running.Add(plugin) ? new Run(this, plugin) : null;
        }
    }

    private sealed class Run(PluginRuns owner, string plugin) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lock)
            {
                owner._running.Remove(plugin);
            }
        }
    }
}
