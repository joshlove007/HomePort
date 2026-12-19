using System.Collections.Concurrent;
using HomePort.Data;

namespace HomePort.Web.Gate;

/// <summary>Who a forward-auth check is about. Guests have group 999 and no user id.</summary>
internal sealed record ForwardAuthIdentity(int? UserId, string Username, string? Email, int GroupId, string? GroupName)
{
    public static ForwardAuthIdentity Guest { get; } = new(null, "Guest", null, Data.GroupLevels.Guest, null);

    /// <summary>The request carried an Organizr session cookie that isn't valid (Organizr then reports a guest email).</summary>
    public bool StaleCookie { get; init; }

    /// <summary>The HomePort session behind a signed-in identity. Server-side only, never sent anywhere.</summary>
    public string? SessionId { get; init; }

    /// <summary>The account's display name, when it has one.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The name to show for the person: <see cref="DisplayName"/>, else <see cref="Username"/>.</summary>
    public string NameToShow => string.IsNullOrWhiteSpace(DisplayName) ? Username : DisplayName;
}

/// <summary>
/// Sessions forward auth checked in the last few seconds. A reverse proxy asks about every request a browser makes
/// (pages, scripts, images), so without this each would cost a database query. Each entry remembers the
/// <see cref="ForwardAuthGeneration"/> it was read under and is ignored once that changed, so signing out, revoking
/// sessions, locking, disabling or deleting a user, or changing their group or security stamp applies at once, also
/// when the admin or import command did it (they publish a new shared stamp, checked on every decision through
/// <see cref="DatabaseVersion"/>). Only a change made outside HomePort (directly in the database) waits up to
/// <see cref="Lifetime"/>. Only valid sessions are kept, and never more than <see cref="MaxEntries"/>, so callers can't
/// fill it with made-up cookies.
/// </summary>
internal sealed class ForwardAuthCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);

    public const int MaxEntries = 10_000;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _sharedLock = new();
    private CachedText? _cookieName;
    private SharedStamp? _shared;
    private SharedRead? _reading;

    /// <summary>
    /// The generation to read sessions under: this process's <see cref="AccessGeneration.Current"/> and the shared stamp.
    /// The stamp is read again with <paramref name="readShared"/> only when <paramref name="databaseVersion"/> (see
    /// <see cref="DatabaseVersion"/>, read just before) differs from the version it was last read under; requests
    /// arriving meanwhile with the same version wait for that one read. Take it before reading the session.
    /// </summary>
    public async Task<ForwardAuthGeneration> GenerationAsync(long databaseVersion, Func<Task<string?>> readShared)
    {
        var local = AccessGeneration.Current;
        if (_shared is { } shared && shared.Version == databaseVersion)
        {
            return new ForwardAuthGeneration(local, shared.Value);
        }

        Task<string> read;
        lock (_sharedLock)
        {
            // A read that finished after the check above published the stamp and stopped being in flight.
            if (_shared is { } published && published.Version == databaseVersion)
            {
                return new ForwardAuthGeneration(local, published.Value);
            }

            if (_reading is not { } reading || reading.Version != databaseVersion)
            {
                reading = new SharedRead(databaseVersion, ReadSharedAsync(databaseVersion, readShared));
                _reading = reading;
            }

            read = reading.Task;
        }

        return new ForwardAuthGeneration(local, await read);
    }

    private async Task<string> ReadSharedAsync(long databaseVersion, Func<Task<string?>> readShared)
    {
        // Runs the rest on the thread pool, so the read never happens while the caller holds the lock.
        await Task.Yield();
        try
        {
            var value = await readShared() ?? string.Empty;
            _shared = new SharedStamp(databaseVersion, value);
            return value;
        }
        finally
        {
            lock (_sharedLock)
            {
                // A failed read isn't shared with later requests; a finished one is in _shared.
                if (_reading?.Version == databaseVersion)
                {
                    _reading = null;
                }
            }
        }
    }

    /// <summary>The identity cached under <paramref name="key"/>, if it's recent and was read under <paramref name="generation"/>.</summary>
    public bool TryGet(string key, ForwardAuthGeneration generation, out ForwardAuthIdentity identity)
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
    public void Add(string key, ForwardAuthIdentity identity, ForwardAuthGeneration generation, DateTimeOffset notAfter)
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
            return cached.Value;
        }

        var name = await read();
        _cookieName = new CachedText(now + Lifetime, name);
        return name;
    }

    public int Count => _entries.Count;

    // A class, so readers on other threads always see a whole value.
    private sealed record CachedText(DateTimeOffset Expires, string Value);

    private sealed record SharedStamp(long Version, string Value);

    private sealed record SharedRead(long Version, Task<string> Task);

    private sealed record Entry(DateTimeOffset Expires, ForwardAuthGeneration Generation, ForwardAuthIdentity Identity);
}

/// <summary>What a forward-auth cache entry was read under: this process's access generation and the shared stamp.</summary>
internal readonly record struct ForwardAuthGeneration(long Local, string Shared);
