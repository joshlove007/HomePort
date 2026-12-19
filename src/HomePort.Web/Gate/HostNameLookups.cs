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
    /// No usable answer (the lookup timed out or failed). A deny list counts it as a match and an allow list as no match,
    /// so a failing lookup never lets anyone through.
    /// </summary>
    Unknown,
}

/// <summary>
/// DNS lookups for the host names an admin listed in <see cref="GateSettings.ResolvableHostNames"/>; callers never pass
/// any other name, so the cache is bounded by that list. Answers are kept for <see cref="Lifetime"/> (a name that
/// doesn't exist for <see cref="NotFoundLifetime"/>; failures and timeouts not at all). After that the old answer is
/// still served while one background lookup refreshes it, until it is twice its lifetime old. Requests asking about
/// the same name at once share one lookup. Tests replace it with a fake (registered in DI), which is why
/// <see cref="ResolveAsync"/> is virtual.
/// </summary>
internal class HostNameLookups(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan NotFoundLifetime = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<string[]?>>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The clock answers are kept by, and that a list's lookup budget runs on.</summary>
    public TimeProvider Time => time;

    /// <summary>Whether <paramref name="name"/> has <paramref name="clientIp"/> as an A record.</summary>
    public async Task<HostNameMatch> MatchAsync(string name, string clientIp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(name, out var entry) && entry.StaleUntil > now)
        {
            if (entry.Expires <= now)
            {
                // Answer from the old entry now; the refresh is shared and nobody waits for it.
                _ = LookUpAsync(name);
            }

            return Compare(entry.Addresses, clientIp);
        }

        var addresses = await LookUpAsync(name).WaitAsync(cancellationToken);
        return addresses is null ? HostNameMatch.Unknown : Compare(addresses, clientIp);
    }

    /// <summary>The name's IPv4 addresses. Separate so tests can answer without DNS.</summary>
    protected virtual Task<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, cancellationToken);

    private static HostNameMatch Compare(string[] addresses, string clientIp) =>
        addresses.Contains(clientIp, StringComparer.Ordinal) ? HostNameMatch.Match : HostNameMatch.NoMatch;

    /// <summary>The lookup already running for <paramref name="name"/>, or a new one, removed again when it's done.</summary>
    private Task<string[]?> LookUpAsync(string name)
    {
        var mine = new Lazy<Task<string[]?>>(() => LookUpAndStoreAsync(name));
        var shared = _inFlight.GetOrAdd(name, mine);
        if (ReferenceEquals(shared, mine))
        {
            shared.Value.ContinueWith(_ => _inFlight.TryRemove(KeyValuePair.Create(name, mine)), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        return shared.Value;
    }

    /// <summary>
    /// The addresses, also stored in the cache, or null when unknown (timeout, error; a failed refresh keeps the old
    /// answer). Shared by every waiting request, so it has its own timeout rather than one request's cancellation.
    /// </summary>
    private async Task<string[]?> LookUpAndStoreAsync(string name)
    {
        string[] addresses;
        TimeSpan lifetime;
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            (addresses, lifetime) = ([.. (await ResolveAsync(name, timeout.Token)).Select(address => address.ToString())], Lifetime);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            // DNS said the name has no address: a real answer, kept only briefly.
            (addresses, lifetime) = ([], NotFoundLifetime);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or ArgumentException)
        {
            return null;
        }

        var now = time.GetUtcNow();
        _cache[name] = new Entry(now + lifetime, now + (2 * lifetime), addresses);
        return addresses;
    }

    private sealed record Entry(DateTimeOffset Expires, DateTimeOffset StaleUntil, string[] Addresses);
}
