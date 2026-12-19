using System.Collections.Concurrent;
using HomePort.Integrations.YouTube;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>
/// YouTube search results by normalized query (trimmed, lower case, single spaces), kept for <see cref="KeepFor"/> so a
/// repeated trailer lookup doesn't spend the admin's quota again. Only successful answers are kept; at most
/// <see cref="MaxEntries"/>, the oldest going first. It also shares a search while it's on its way to YouTube
/// (<see cref="Start"/>, <see cref="Running"/>), so identical searches at the same time make one call. A singleton.
/// </summary>
internal sealed class YouTubeSearchCache(TimeProvider time)
{
    public const int MaxEntries = 500;

    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    private readonly Dictionary<string, (DateTimeOffset Until, IReadOnlyList<YouTubeVideo> Videos)> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, Task<YouTubeAnswer>> _running = new(StringComparer.Ordinal);

    public static string Normalize(string query) =>
        string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>The search for <paramref name="query"/> that is on its way to YouTube right now, or null.</summary>
    public Task<YouTubeAnswer>? Running(string query) => _running.TryGetValue(Normalize(query), out var search) ? search : null;

    /// <summary>
    /// Runs <paramref name="search"/> for <paramref name="query"/>, or joins the one already running. A successful answer
    /// is kept before the search stops counting as running, so a search arriving then finds it in the cache.
    /// </summary>
    public Task<YouTubeAnswer> Start(string query, Func<Task<YouTubeAnswer>> search)
    {
        var key = Normalize(query);
        var answer = new TaskCompletionSource<YouTubeAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        while (!_running.TryAdd(key, answer.Task))
        {
            if (_running.TryGetValue(key, out var running))
            {
                return running;
            }
        }

        _ = RunAsync();
        return answer.Task;

        async Task RunAsync()
        {
            try
            {
                var result = await search();
                if (result.Videos is { } videos)
                {
                    Keep(query, videos);
                }

                answer.SetResult(result);
            }
            catch (Exception exception)
            {
                answer.SetException(exception);
            }
            finally
            {
                _running.TryRemove(new KeyValuePair<string, Task<YouTubeAnswer>>(key, answer.Task));
            }
        }
    }

    public IReadOnlyList<YouTubeVideo>? Find(string query)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(Normalize(query), out var entry) && time.GetUtcNow() < entry.Until ? entry.Videos : null;
        }
    }

    public void Keep(string query, IReadOnlyList<YouTubeVideo> videos)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            foreach (var expired in _entries.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToList())
            {
                _entries.Remove(expired);
            }

            while (_entries.Count >= MaxEntries)
            {
                _entries.Remove(_entries.MinBy(pair => pair.Value.Until).Key);
            }

            _entries[Normalize(query)] = (now + KeepFor, videos);
        }
    }
}
