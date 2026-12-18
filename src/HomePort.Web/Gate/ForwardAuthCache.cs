using System.Collections.Concurrent;

namespace HomePort.Web.Gate;

/// <summary>Who a forward-auth check is about. Guests have group 999 and no user id.</summary>
internal sealed record ForwardAuthIdentity(int? UserId, string Username, string? Email, int GroupId, string? GroupName)
{
    public static ForwardAuthIdentity Guest { get; } = new(null, "Guest", null, Data.GroupLevels.Guest, null);

    /// <summary>The request carried an Organizr session cookie that isn't valid (Organizr then reports a guest email).</summary>
    public bool StaleCookie { get; init; }

    /// <summary>The HomePort session behind a signed-in identity. Server-side only, never sent anywhere.</summary>
    public string? SessionId { get; init; }
}

/// <summary>
/// Sessions forward auth checked in the last few seconds. A reverse proxy asks about every request a browser makes
/// (pages, scripts, images), so without this each would cost a database query. Each entry remembers the
/// <see cref="Data.AccessGeneration"/> it was read under and is ignored once that changed, so signing out, revoking
/// sessions, locking, disabling or deleting a user, or changing their group or security stamp applies at once. Only a
/// change made outside HomePort (directly in the database) waits up to <see cref="Lifetime"/>. Only valid sessions are
/// kept, and never more than <see cref="MaxEntries"/>, so callers can't fill it with made-up cookies.
/// </summary>
internal sealed class ForwardAuthCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);

    public const int MaxEntries = 10_000;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private CachedName? _cookieName;

    /// <summary>The identity cached under <paramref name="key"/>, if it's recent and was read under <paramref name="generation"/>.</summary>
    public bool TryGet(string key, long generation, out ForwardAuthIdentity identity)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            if (entry.Generation == generation && entry.Expires > time.GetUtcNow())
            {
                identity = entry.Identity;
                return true;
            }

            _entries.TryRemove(KeyValuePair.Create(key, entry));
        }

        identity = ForwardAuthIdentity.Guest;
        return false;
    }

    /// <summary>
    /// Remembers <paramref name="identity"/>, read from the database under <paramref name="generation"/> (taken before the
    /// read), for <see cref="Lifetime"/> or until <paramref name="notAfter"/> (the session's or cookie's expiry) if sooner.
    /// </summary>
    public void Add(string key, ForwardAuthIdentity identity, long generation, DateTimeOffset notAfter)
    {
        if (_entries.Count >= MaxEntries)
        {
            // Simpler than tracking age, and still bounded: everyone is looked up again once.
            _entries.Clear();
        }

        var expires = time.GetUtcNow() + Lifetime;
        _entries[key] = new Entry(notAfter < expires ? notAfter : expires, generation, identity);
    }

    /// <summary>The compat cookie's name (<c>organizr_token_&lt;uuid&gt;</c>), read from the settings at most every <see cref="Lifetime"/>.</summary>
    public async Task<string> CookieNameAsync(Func<Task<string>> read)
    {
        var now = time.GetUtcNow();
        if (_cookieName is { } cached && cached.Expires > now)
        {
            return cached.Name;
        }

        var name = await read();
        _cookieName = new CachedName(now + Lifetime, name);
        return name;
    }

    public int Count => _entries.Count;

    // A class, so readers on other threads always see a whole value.
    private sealed record CachedName(DateTimeOffset Expires, string Name);

    private sealed record Entry(DateTimeOffset Expires, long Generation, ForwardAuthIdentity Identity);
}
