using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace HomePort.Integrations.AdGuard;

/// <summary>How asking AdGuard Home went.</summary>
public enum AdGuardOutcome
{
    Ok,

    /// <summary>AdGuard Home refused the user name and password (or wants some and got none).</summary>
    CredentialsRejected,

    /// <summary>AdGuard Home answered, but not with numbers HomePort could read.</summary>
    RequestFailed,

    /// <summary>AdGuard Home couldn't be reached (connection, TLS or timeout).</summary>
    Unreachable,
}

/// <summary>The outcome of asking AdGuard Home and, when it worked, its numbers.</summary>
public sealed record AdGuardResult(AdGuardOutcome Outcome, AdGuardStats? Stats = null);

/// <summary>
/// Asks AdGuard Home for its numbers and remembers the answers in memory, at most <see cref="MaxEntries"/>
/// configurations. AdGuard Home has no sessions (every call carries the basic sign-in), so what's kept per configured
/// server is the last answer, failures included, reused for <see cref="ResultLifetime"/>, and a refused sign-in, not
/// tried again for <see cref="RefusedLoginPause"/>: AdGuard Home blocks an address after a few failed sign-ins, which
/// would lock its owner out too. Each server's calls run one at a time. Entries come only from saved settings, never
/// from a request. Registered as a singleton.
/// </summary>
public sealed class AdGuardConnections(TimeProvider time)
{
    public const int MaxEntries = 4;

    public static readonly TimeSpan ResultLifetime = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan RefusedLoginPause = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How many configurations have a cached result.</summary>
    internal int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// The numbers of the AdGuard Home at <paramref name="server"/>. With <paramref name="fresh"/> (connection tests)
    /// the call still waits its turn, but nothing cached is used or kept and a recent refusal doesn't stop it.
    /// </summary>
    public async Task<AdGuardResult> GetStatsAsync(
        AdGuardClient client, IntegrationServer server, AdGuardCredentials? credentials, bool fresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(server);
        if (Acquire(Key(server, credentials)) is not { } entry)
        {
            // Every slot is in use by a call that's running or waiting: refuse rather than drop one of them.
            return new AdGuardResult(AdGuardOutcome.RequestFailed);
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                if (fresh)
                {
                    return await RunAsync(client, credentials, entry, cancellationToken);
                }

                var now = time.GetUtcNow();
                if (entry.Result is { } cached && now - entry.ResultAt < ResultLifetime)
                {
                    return cached;
                }

                var result = now < entry.RefusedUntil
                    ? new AdGuardResult(AdGuardOutcome.CredentialsRejected)
                    : await RunAsync(client, credentials, entry, cancellationToken);
                (entry.Result, entry.ResultAt) = (result, time.GetUtcNow());
                return result;
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        finally
        {
            Unpin(entry);
        }
    }

    private async Task<AdGuardResult> RunAsync(AdGuardClient client, AdGuardCredentials? credentials, Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            var stats = await client.GetStatsAsync(credentials, cancellationToken);
            if (stats.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                // From when the refusal arrived: a slow answer mustn't use up part of the pause.
                entry.RefusedUntil = time.GetUtcNow() + RefusedLoginPause;
                return new AdGuardResult(AdGuardOutcome.CredentialsRejected);
            }

            if (!stats.IsSuccess)
            {
                return new AdGuardResult(AdGuardOutcome.RequestFailed);
            }

            entry.RefusedUntil = default;

            // Whether filtering is on is extra: when that call fails in any way (error status, unreadable body, timeout,
            // connection), the card still has its numbers.
            var filtering = await FilteringAsync(client, credentials, cancellationToken);
            var parsed = AdGuardStats.From(stats.Body!.Value, filtering);
            return parsed is null ? new AdGuardResult(AdGuardOutcome.RequestFailed) : new AdGuardResult(AdGuardOutcome.Ok, parsed);
        }
        catch (Exception exception) when (IsTransport(exception) && !cancellationToken.IsCancellationRequested)
        {
            return new AdGuardResult(AdGuardOutcome.Unreachable);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Anything else AdGuard Home's answers cause is a failed request, cached like any other, never a crash.
            return new AdGuardResult(AdGuardOutcome.RequestFailed);
        }
    }

    /// <summary>The filtering status, or null when it couldn't be had. Only the caller going away is passed on.</summary>
    private static async Task<System.Text.Json.JsonElement?> FilteringAsync(AdGuardClient client, AdGuardCredentials? credentials, CancellationToken cancellationToken)
    {
        try
        {
            var filtering = await client.GetFilteringStatusAsync(credentials, cancellationToken);
            return filtering.IsSuccess ? filtering.Body : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The entry for <paramref name="key"/>, pinned for this call (running or waiting) so it's never dropped underneath
    /// it. A new configuration takes a free slot or the least recently used idle one; null when all are pinned.
    /// </summary>
    private Entry? Acquire(string key)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                if (_entries.Count >= MaxEntries)
                {
                    var idle = _entries.Where(pair => pair.Value.Users == 0).OrderBy(pair => pair.Value.LastUsed).Select(pair => pair.Key).FirstOrDefault();
                    if (idle is null)
                    {
                        return null;
                    }

                    _entries.Remove(idle);
                }

                entry = new Entry();
                _entries[key] = entry;
            }

            entry.Users++;
            entry.LastUsed = time.GetTimestamp();
            return entry;
        }
    }

    private void Unpin(Entry entry)
    {
        lock (_lock)
        {
            entry.Users--;
        }
    }

    /// <summary>One entry per URL, TLS choice and account; the password only as part of a hash.</summary>
    private static string Key(IntegrationServer server, AdGuardCredentials? credentials) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            server.BaseUri.AbsoluteUri, server.DisableCertCheck, server.UseCustomCertificate,
            credentials is null ? "-" : "+" + credentials.Username, credentials?.Password ?? string.Empty))));

    private static bool IsTransport(Exception exception) =>
        exception is HttpRequestException or OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException;

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public DateTimeOffset RefusedUntil { get; set; }

        public AdGuardResult? Result { get; set; }

        public DateTimeOffset ResultAt { get; set; }

        public long LastUsed { get; set; }

        /// <summary>Calls running or waiting for this server; only touched under the lock.</summary>
        public int Users { get; set; }
    }
}
