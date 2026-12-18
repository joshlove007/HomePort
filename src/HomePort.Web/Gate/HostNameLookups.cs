using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace HomePort.Web.Gate;

/// <summary>
/// Looks up host names in forward-auth allow and deny lists, only when an admin turned on
/// <see cref="GateSettings.ResolveListHostNames"/>. The list is part of the request URL, and public traffic reaches
/// HomePort through the trusted proxy too, so anyone can put names in it: answers are cached per name for
/// <see cref="Lifetime"/> (at most <see cref="MaxNames"/> names), and only <see cref="MaxConcurrent"/> lookups run at a
/// time across all requests; when they're all busy, the name simply doesn't match. Tests replace it with a fake
/// (registered in DI), which is why <see cref="ResolveAsync"/> is virtual.
/// </summary>
internal class HostNameLookups(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public const int MaxNames = 1000;

    public const int MaxConcurrent = 4;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private int _running;

    public int Count => _cache.Count;

    /// <summary>Whether <paramref name="name"/> has <paramref name="clientIp"/> as an A record (from the cache when it can).</summary>
    public async Task<bool> MatchesAsync(string name, string clientIp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (!_cache.TryGetValue(name, out var entry) || entry.Expires <= now)
        {
            // A counter rather than a SemaphoreSlim: never waits, and nothing to dispose.
            if (Interlocked.Increment(ref _running) > MaxConcurrent)
            {
                Interlocked.Decrement(ref _running);
                return false;
            }

            try
            {
                entry = new Entry(now + Lifetime, await LookUpAsync(name, cancellationToken));
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }

            if (_cache.Count >= MaxNames)
            {
                // Simpler than tracking age, and still bounded: names are looked up again once.
                _cache.Clear();
            }

            _cache[name] = entry;
        }

        return entry.Addresses.Contains(clientIp, StringComparer.Ordinal);
    }

    /// <summary>The name's IPv4 addresses. Separate so tests can answer without DNS.</summary>
    protected virtual Task<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, cancellationToken);

    private async Task<string[]> LookUpAsync(string name, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            return [.. (await ResolveAsync(name, timeout.Token)).Select(address => address.ToString())];
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or ArgumentException && !cancellationToken.IsCancellationRequested)
        {
            // A name that doesn't resolve (in time) matches nobody; that answer is cached too.
            return [];
        }
    }

    private sealed record Entry(DateTimeOffset Expires, string[] Addresses);
}
