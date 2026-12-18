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
/// HomePort through the trusted proxy too, so anyone can put names in it. Answers are cached per name for
/// <see cref="Lifetime"/> (a name that doesn't exist for <see cref="NotFoundLifetime"/>; failures and timeouts not at
/// all), for at most <see cref="MaxNames"/> names: when the cache is full of live entries, new names aren't looked up
/// and are <see cref="HostNameMatch.Unknown"/>, so made-up names can't push out real ones. Only
/// <see cref="MaxConcurrent"/> lookups run at a time across all requests. Tests replace it with a fake (registered in
/// DI), which is why <see cref="ResolveAsync"/> is virtual.
/// </summary>
internal class HostNameLookups(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan NotFoundLifetime = TimeSpan.FromSeconds(10);

    public const int MaxNames = 1000;

    public const int MaxConcurrent = 4;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private int _running;

    public int Count => _cache.Count;

    /// <summary>
    /// Whether <paramref name="name"/> has <paramref name="clientIp"/> as an A record, from the cache when it can. Without
    /// <paramref name="mayLookUp"/> only the cache answers. <c>LookedUp</c> says whether DNS was actually queried.
    /// </summary>
    public async Task<(HostNameMatch Match, bool LookedUp)> MatchAsync(string name, string clientIp, bool mayLookUp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(name, out var entry) && entry.Expires > now)
        {
            return (Compare(entry.Addresses, clientIp), false);
        }

        if (!mayLookUp || !HasRoom(now))
        {
            return (HostNameMatch.Unknown, false);
        }

        // A counter rather than a SemaphoreSlim: never waits, and nothing to dispose.
        if (Interlocked.Increment(ref _running) > MaxConcurrent)
        {
            Interlocked.Decrement(ref _running);
            return (HostNameMatch.Unknown, false);
        }

        string[]? addresses;
        TimeSpan lifetime;
        try
        {
            (addresses, lifetime) = await LookUpAsync(name, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }

        if (addresses is null)
        {
            return (HostNameMatch.Unknown, true);
        }

        if (HasRoom(now))
        {
            _cache[name] = new Entry(now + lifetime, addresses);
        }

        return (Compare(addresses, clientIp), true);
    }

    /// <summary>The name's IPv4 addresses. Separate so tests can answer without DNS.</summary>
    protected virtual Task<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, cancellationToken);

    private static HostNameMatch Compare(string[] addresses, string clientIp) =>
        addresses.Contains(clientIp, StringComparer.Ordinal) ? HostNameMatch.Match : HostNameMatch.NoMatch;

    // True when there's room for another name, after dropping expired ones if the cache is full.
    private bool HasRoom(DateTimeOffset now)
    {
        if (_cache.Count < MaxNames)
        {
            return true;
        }

        foreach (var (name, entry) in _cache)
        {
            if (entry.Expires <= now)
            {
                _cache.TryRemove(name, out _);
            }
        }

        return _cache.Count < MaxNames;
    }

    /// <summary>The addresses and how long to keep them; null addresses when the answer is unknown (timeout, error).</summary>
    private async Task<(string[]? Addresses, TimeSpan Lifetime)> LookUpAsync(string name, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            return ([.. (await ResolveAsync(name, timeout.Token)).Select(address => address.ToString())], Lifetime);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            // DNS said the name has no address: a real answer, kept only briefly.
            return ([], NotFoundLifetime);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or ArgumentException && !cancellationToken.IsCancellationRequested)
        {
            return (null, TimeSpan.Zero);
        }
    }

    private sealed record Entry(DateTimeOffset Expires, string[] Addresses);
}
