using HomePort.Integrations.YouTube;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>
/// YouTube search results by normalized query (trimmed, lower case, single spaces), kept for <see cref="KeepFor"/> so a
/// repeated trailer lookup doesn't spend the admin's quota again. Only successful answers are kept; at most
/// <see cref="MaxEntries"/>, the oldest going first. A singleton.
/// </summary>
internal sealed class YouTubeSearchCache(TimeProvider time)
{
    public const int MaxEntries = 500;

    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    private readonly Dictionary<string, (DateTimeOffset Until, IReadOnlyList<YouTubeVideo> Videos)> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public static string Normalize(string query) =>
        string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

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
