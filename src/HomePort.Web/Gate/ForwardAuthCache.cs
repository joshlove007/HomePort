using System.Collections.Concurrent;

namespace HomePort.Web.Gate;

/// <summary>Who a forward-auth check is about. Guests have group 999 and no user id.</summary>
internal sealed record ForwardAuthIdentity(int? UserId, string Username, string? Email, int GroupId, string? GroupName)
{
    public static ForwardAuthIdentity Guest { get; } = new(null, "Guest", null, Data.GroupLevels.Guest, null);

    /// <summary>The request carried an Organizr session cookie that isn't valid (Organizr then reports a guest email).</summary>
    public bool StaleCookie { get; init; }
}

/// <summary>
/// Sessions forward auth checked in the last few seconds. A reverse proxy asks about every request a browser makes
/// (pages, scripts, images), so without this each would cost a database query. The price: revoking a session, signing
/// out, locking a user or changing their group reaches forward auth up to <see cref="Lifetime"/> later. Only valid
/// sessions are kept, and never more than <see cref="MaxEntries"/>, so callers can't fill it with made-up cookies.
/// </summary>
internal sealed class ForwardAuthCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);

    public const int MaxEntries = 10_000;

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, ForwardAuthIdentity Identity)> _entries = new(StringComparer.Ordinal);
    private CachedName? _cookieName;

    public bool TryGet(string key, out ForwardAuthIdentity identity)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            if (entry.Expires > time.GetUtcNow())
            {
                identity = entry.Identity;
                return true;
            }

            _entries.TryRemove(key, out _);
        }

        identity = ForwardAuthIdentity.Guest;
        return false;
    }

    public void Add(string key, ForwardAuthIdentity identity)
    {
        if (_entries.Count >= MaxEntries)
        {
            // Simpler than tracking age, and still bounded: everyone is looked up again once.
            _entries.Clear();
        }

        _entries[key] = (time.GetUtcNow() + Lifetime, identity);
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
}
