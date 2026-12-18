using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace HomePort.Web.Gate;

/// <summary>What a host-name list entry says about the client address.</summary>
internal enum HostNameMatch
{
    NoMatch,
    Match,

    /// <summary>
    /// Couldn't tell: lookups busy, timed out or failed, the cache full of live names, or too many new names in one list.
    /// A deny list counts it as a match and an allow list as no match, so a failing lookup never lets anyone through.
    /// </summary>
    Unknown,
}

/// <summary>
/// Looks up host names in forward-auth allow and deny lists, only when an admin turned on
/// <see cref="GateSettings.ResolveListHostNames"/>. The list is part of the request URL, and public traffic reaches
/// HomePort through the trusted proxy too, so anyone can put names in it.
/// <list type="bullet">
/// <item>Answers are cached per name for <see cref="Lifetime"/> (a name that doesn't exist for
/// <see cref="NotFoundLifetime"/>; failures and timeouts not at all). After that the old answer is still served while
/// one lookup refreshes it in the background, until it is twice its lifetime old; then the name counts as unknown
/// again.</item>
/// <item>Requests asking about the same name at once share one lookup, and only <see cref="MaxConcurrent"/> lookups run
/// at a time across all requests.</item>
/// <item>At most <see cref="MaxNames"/> names are kept. When the cache is full, answers past their lifetime make room;
/// current ones are never pushed out, so new names are <see cref="HostNameMatch.Unknown"/> instead and made-up names
/// can't evict real ones.</item>
/// </list>
/// Tests replace it with a fake (registered in DI), which is why <see cref="ResolveAsync"/> is virtual.
/// </summary>
internal class HostNameLookups(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan NotFoundLifetime = TimeSpan.FromSeconds(10);

    public const int MaxNames = 1000;

    public const int MaxConcurrent = 4;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<string[]?>>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private int _running;

    public int Count => _cache.Count;

    /// <summary>
    /// Whether <paramref name="name"/> has <paramref name="clientIp"/> as an A record, from the cache when it can (stale
    /// answers included, see the class summary). A name with no usable answer waits for a lookup: one already running
    /// for it, or, with <paramref name="mayLookUp"/>, a new one. <c>LookedUp</c> says whether this call started a lookup.
    /// </summary>
    public async Task<(HostNameMatch Match, bool LookedUp)> MatchAsync(string name, string clientIp, bool mayLookUp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(name, out var entry) && entry.StaleUntil > now)
        {
            if (entry.Expires <= now)
            {
                // Answer from the old entry now; the refresh is shared and nobody waits for it.
                _ = StartOrJoin(name, out _);
            }

            return (Compare(entry.Addresses, clientIp), false);
        }

        var running = _inFlight.ContainsKey(name);
        if (!running && (!mayLookUp || !HasRoom(now)))
        {
            return (HostNameMatch.Unknown, false);
        }

        var addresses = await StartOrJoin(name, out var started).WaitAsync(cancellationToken);
        return (addresses is null ? HostNameMatch.Unknown : Compare(addresses, clientIp), started);
    }

    /// <summary>The name's IPv4 addresses. Separate so tests can answer without DNS.</summary>
    protected virtual Task<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, cancellationToken);

    private static HostNameMatch Compare(string[] addresses, string clientIp) =>
        addresses.Contains(clientIp, StringComparer.Ordinal) ? HostNameMatch.Match : HostNameMatch.NoMatch;

    /// <summary>The lookup running for <paramref name="name"/>, or a new one (<paramref name="started"/>) when there is none.</summary>
    private Task<string[]?> StartOrJoin(string name, out bool started)
    {
        var mine = new Lazy<Task<string[]?>>(() => LookUpAndStoreAsync(name));
        var shared = _inFlight.GetOrAdd(name, mine);
        started = ReferenceEquals(shared, mine);
        var task = shared.Value;
        if (started)
        {
            task.ContinueWith(_ => _inFlight.TryRemove(KeyValuePair.Create(name, mine)), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        return task;
    }

    /// <summary>
    /// One shared lookup: the addresses (also stored in the cache), or null when unknown (no free slot, timeout, error).
    /// It isn't tied to any one request, so it uses its own timeout rather than a request's cancellation.
    /// </summary>
    private async Task<string[]?> LookUpAndStoreAsync(string name)
    {
        // A counter rather than a SemaphoreSlim: never waits, and nothing to dispose.
        if (Interlocked.Increment(ref _running) > MaxConcurrent)
        {
            Interlocked.Decrement(ref _running);
            return null;
        }

        string[]? addresses;
        TimeSpan lifetime;
        try
        {
            (addresses, lifetime) = await LookUpAsync(name);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }

        // A failed refresh keeps the old answer until it's too stale.
        var now = time.GetUtcNow();
        if (addresses is not null && (_cache.ContainsKey(name) || HasRoom(now)))
        {
            _cache[name] = new Entry(now + lifetime, now + (2 * lifetime), addresses);
        }

        return addresses;
    }

    // True when there's room for another name, after dropping answers too stale to serve and, if still full, expired ones.
    private bool HasRoom(DateTimeOffset now)
    {
        if (_cache.Count < MaxNames)
        {
            return true;
        }

        Evict(entry => entry.StaleUntil <= now);
        if (_cache.Count >= MaxNames)
        {
            Evict(entry => entry.Expires <= now);
        }

        return _cache.Count < MaxNames;
    }

    private void Evict(Func<Entry, bool> expired)
    {
        foreach (var (name, entry) in _cache)
        {
            if (expired(entry))
            {
                _cache.TryRemove(KeyValuePair.Create(name, entry));
            }
        }
    }

    /// <summary>The addresses and how long to keep them; null addresses when the answer is unknown (timeout, error).</summary>
    private async Task<(string[]? Addresses, TimeSpan Lifetime)> LookUpAsync(string name)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            return ([.. (await ResolveAsync(name, timeout.Token)).Select(address => address.ToString())], Lifetime);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            // DNS said the name has no address: a real answer, kept only briefly.
            return ([], NotFoundLifetime);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or ArgumentException)
        {
            return (null, TimeSpan.Zero);
        }
    }

    private sealed record Entry(DateTimeOffset Expires, DateTimeOffset StaleUntil, string[] Addresses);
}
