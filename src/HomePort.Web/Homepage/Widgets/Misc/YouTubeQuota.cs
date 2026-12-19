namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>
/// YouTube's free quota allows about a hundred searches a day, so searches that would reach YouTube are counted over a
/// sliding 24 hours, per person and for everyone together, in memory. A singleton. At most <see cref="MaxPeople"/> people
/// are tracked; past that, ones with no search in the last day go, and if that isn't enough a new person is refused.
/// </summary>
internal sealed class YouTubeQuota(TimeProvider time)
{
    public const int MaxPeople = 10_000;

    public static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private readonly Queue<DateTimeOffset> _everyone = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _people = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>
    /// Counts a search for <paramref name="person"/> unless they had <paramref name="perPerson"/> in the last day or
    /// everyone together had <paramref name="everyone"/>; false then, and nothing is counted.
    /// </summary>
    public bool TryHit(string person, int perPerson, int everyone)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            Trim(_everyone, now);
            if (_everyone.Count >= everyone || Find(person, now) is not { } searches)
            {
                return false;
            }

            Trim(searches, now);
            if (searches.Count >= perPerson)
            {
                return false;
            }

            searches.Enqueue(now);
            _everyone.Enqueue(now);
            return true;
        }
    }

    private Queue<DateTimeOffset>? Find(string person, DateTimeOffset now)
    {
        if (_people.TryGetValue(person, out var searches))
        {
            return searches;
        }

        if (_people.Count >= MaxPeople)
        {
            foreach (var (idle, queue) in _people.ToList())
            {
                Trim(queue, now);
                if (queue.Count == 0)
                {
                    _people.Remove(idle);
                }
            }

            if (_people.Count >= MaxPeople)
            {
                return null;
            }
        }

        searches = new Queue<DateTimeOffset>();
        _people[person] = searches;
        return searches;
    }

    private static void Trim(Queue<DateTimeOffset> searches, DateTimeOffset now)
    {
        while (searches.Count > 0 && now - searches.Peek() >= Day)
        {
            searches.Dequeue();
        }
    }
}
