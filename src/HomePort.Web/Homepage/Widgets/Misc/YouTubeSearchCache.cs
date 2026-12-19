using System.Collections.Concurrent;
using HomePort.Integrations.YouTube;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>
/// YouTube search results by normalized query (trimmed, lower case, single spaces), kept for <see cref="KeepFor"/> so a
/// repeated trailer lookup doesn't spend the admin's quota again. Only successful answers are kept; at most
/// <see cref="MaxEntries"/>, the oldest going first. It also shares a search while it's on its way to YouTube
/// (<see cref="Search"/>), so identical searches at the same time make one call and spend one quota slot. A singleton.
/// </summary>
/// <summary>
/// How a shared search ended: the <paramref name="Videos"/>; none and <paramref name="Limited"/> when the quota refused the
/// search that would have made the call; none otherwise when YouTube answered, but not with results.
/// </summary>
internal sealed record YouTubeSearch(IReadOnlyList<YouTubeVideo>? Videos, bool Limited);

internal sealed class YouTubeSearchCache(TimeProvider time)
{
    public const int MaxEntries = 500;

    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    private readonly Dictionary<string, (DateTimeOffset Until, IReadOnlyList<YouTubeVideo> Videos)> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, Task<YouTubeSearch>> _running = new(StringComparer.Ordinal);

    public static string Normalize(string query) =>
        string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>
    /// The answer for <paramref name="query"/>, sharing a search that's already on its way to YouTube (then
    /// <paramref name="joined"/> is true). Only the search that starts the call (the winner) runs <paramref name="admit"/>,
    /// the quota check, and only after looking in the cache once more, since a search that ended just before may have
    /// left the answer there: joiners and cache hits never touch the quota. A refused admission is the
    /// <see cref="YouTubeSearch.Limited"/> answer for everyone who joined. A successful answer is kept before the search
    /// stops counting as running, so a search arriving then finds it in the cache.
    /// </summary>
    public Task<YouTubeSearch> Search(string query, Func<bool> admit, Func<Task<YouTubeAnswer>> search, out bool joined)
    {
        var key = Normalize(query);
        var answer = new TaskCompletionSource<YouTubeSearch>(TaskCreationOptions.RunContinuationsAsynchronously);
        while (!_running.TryAdd(key, answer.Task))
        {
            if (_running.TryGetValue(key, out var running))
            {
                joined = true;
                return running;
            }
        }

        joined = false;
        _ = RunAsync();
        return answer.Task;

        async Task RunAsync()
        {
            YouTubeSearch? outcome = null;
            Exception? error = null;
            try
            {
                if (Find(query) is { } cached)
                {
                    outcome = new YouTubeSearch(cached, Limited: false);
                }
                else if (!admit())
                {
                    outcome = new YouTubeSearch(null, Limited: true);
                }
                else
                {
                    var result = await search();
                    if (result.Videos is { } videos)
                    {
                        Keep(query, videos);
                    }

                    outcome = new YouTubeSearch(result.Videos, Limited: false);
                }
            }
            catch (Exception exception)
            {
                error = exception;
            }

            // Stop counting as running before anyone hears the answer, so a joiner that retries after a refusal
            // starts its own search instead of rejoining this finished one.
            _running.TryRemove(new KeyValuePair<string, Task<YouTubeSearch>>(key, answer.Task));
            if (error is null)
            {
                answer.SetResult(outcome!);
            }
            else
            {
                answer.SetException(error);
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
