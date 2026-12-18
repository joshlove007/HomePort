using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HomePort.Integrations.Pihole;

/// <summary>How asking one Pi-hole went.</summary>
public enum PiholeOutcome
{
    Ok,

    /// <summary>Pi-hole refused the password (or a Pi-hole with a password was asked without one), or rate-limited the sign-in.</summary>
    CredentialsRejected,

    /// <summary>Pi-hole answered, but not with numbers HomePort could read.</summary>
    RequestFailed,

    /// <summary>Pi-hole couldn't be reached (connection, TLS or timeout).</summary>
    Unreachable,
}

/// <summary>The outcome of asking one Pi-hole and, when it worked, its numbers.</summary>
public sealed record PiholeResult(PiholeOutcome Outcome, PiholeStats? Stats = null);

/// <summary>
/// Signs in to Pi-holes and keeps their sessions in memory (never in the browser): at most <see cref="MaxEntries"/>
/// configurations. Pi-hole only has a few session slots, so HomePort reuses one session per Pi-hole until Pi-hole
/// answers 401, then signs in again once, and logs a session out (<c>DELETE /api/auth</c>) when it's dropped: when the
/// settings for that Pi-hole change, when the least recently used one makes room, and after a connection test. Each
/// Pi-hole's calls run one at a time and the last answer, failures included, is reused for <see cref="ResultLifetime"/>;
/// a refused sign-in isn't tried again for <see cref="RefusedLoginPause"/> (Pi-hole rate-limits sign-ins). Entries
/// come only from saved settings, never from a request. Registered as a singleton.
/// </summary>
public sealed class PiholeConnections(TimeProvider time)
{
    public const int MaxEntries = 8;

    public const int TopBlockedCount = 5;

    public static readonly TimeSpan ResultLifetime = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan RefusedLoginPause = TimeSpan.FromSeconds(30);

    /// <summary>How long a logout of a dropped session may take; it never holds up anything for longer.</summary>
    public static readonly TimeSpan LogoutTimeout = TimeSpan.FromSeconds(5);

    private const int MaxSidLength = 512;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How many Pi-hole configurations have a cached session or result.</summary>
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
    /// The numbers of the Pi-hole at <paramref name="server"/>. <paramref name="clients"/> makes the client for a server
    /// (also for logging out sessions of servers that are dropped). With <paramref name="fresh"/> (connection tests)
    /// the call still waits its turn, but signs in on its own, logs out afterwards and nothing cached is used or kept.
    /// </summary>
    public async Task<PiholeResult> GetStatsAsync(
        Func<IntegrationServer, PiholeClient> clients, IntegrationServer server, string? password, bool topBlocked, bool fresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(server);
        var (entry, dropped) = Acquire(Key(server, password), server);
        await LogoutAsync(clients, dropped);
        if (entry is null)
        {
            // Every slot is in use by a call that's running or waiting: refuse rather than drop one of them.
            return new PiholeResult(PiholeOutcome.RequestFailed);
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                var client = clients(server);
                if (fresh)
                {
                    var test = new Entry(server);
                    try
                    {
                        return await RunAsync(client, password, test, topBlocked, cancellationToken);
                    }
                    finally
                    {
                        await LogoutAsync(clients, [test]);
                    }
                }

                var now = time.GetUtcNow();
                if (entry.Result is { } cached && entry.ResultTopBlocked == topBlocked && now - entry.ResultAt < ResultLifetime)
                {
                    return cached;
                }

                var result = now < entry.RefusedUntil
                    ? new PiholeResult(PiholeOutcome.CredentialsRejected)
                    : await RunAsync(client, password, entry, topBlocked, cancellationToken);
                (entry.Result, entry.ResultTopBlocked, entry.ResultAt) = (result, topBlocked, time.GetUtcNow());
                return result;
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        finally
        {
            if (Unpin(entry))
            {
                // Retired by RetainAsync while this call used it: its session ends now that nobody does.
                await LogoutAsync(clients, [entry]);
            }
        }
    }

    /// <summary>
    /// After the saved settings changed: drops every cached entry that isn't one of the <paramref name="configured"/>
    /// Pi-holes (address, certificate options and password as saved) and logs out its session, so a Pi-hole that was
    /// removed, moved or given a new password doesn't keep a seat taken. An entry still in use is logged out as soon
    /// as its last call is done.
    /// </summary>
    public async Task RetainAsync(Func<IntegrationServer, PiholeClient> clients, IEnumerable<(IntegrationServer Server, string? Password)> configured)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(configured);
        var keep = configured.Select(c => Key(c.Server, c.Password)).ToHashSet(StringComparer.Ordinal);
        var dropped = new List<Entry>();
        lock (_lock)
        {
            foreach (var (key, entry) in _entries.Where(pair => !keep.Contains(pair.Key)).ToList())
            {
                _entries.Remove(key);
                if (entry.Users == 0)
                {
                    dropped.Add(entry);
                }
                else
                {
                    entry.Retired = true;
                }
            }
        }

        await LogoutAsync(clients, dropped);
    }

    private async Task<PiholeResult> RunAsync(PiholeClient client, string? password, Entry entry, bool topBlocked, CancellationToken cancellationToken)
    {
        try
        {
            var reused = entry.Sid is not null;
            if (!reused && password is not null && await SignInAsync(client, password, entry, cancellationToken) is { } refused)
            {
                return refused;
            }

            var summary = await client.GetSummaryAsync(entry.Sid, cancellationToken);
            if (summary.Status == HttpStatusCode.Unauthorized && reused && password is not null)
            {
                // Pi-hole no longer takes the session (restart, expiry): end it there in case it still holds a seat, and
                // sign in again, once.
                var stale = entry.Sid!;
                entry.Sid = null;
                await LogoutAsync(client, stale);
                if (await SignInAsync(client, password, entry, cancellationToken) is { } again)
                {
                    return again;
                }

                summary = await client.GetSummaryAsync(entry.Sid, cancellationToken);
            }

            if (summary.Status == HttpStatusCode.Unauthorized)
            {
                // Without a password: this Pi-hole has one. With one: it just took the password but not the session it
                // gave out. End that session there (or it holds one of Pi-hole's few seats until it expires) and pause
                // like after a refused sign-in, so refreshes don't sign in again and again.
                if (entry.Sid is { } issued)
                {
                    entry.Sid = null;
                    await LogoutAsync(client, issued);
                }

                if (password is not null)
                {
                    entry.RefusedUntil = time.GetUtcNow() + RefusedLoginPause;
                }

                return new PiholeResult(PiholeOutcome.CredentialsRejected);
            }

            if (!summary.IsSuccess)
            {
                return new PiholeResult(PiholeOutcome.RequestFailed);
            }

            // The top list is extra: when it fails in any way (error status, unreadable body, timeout, connection), the
            // card still has its numbers.
            var top = topBlocked ? await TopBlockedAsync(client, entry.Sid, cancellationToken) : null;
            var stats = PiholeStats.From(summary.Body!.Value, top, TopBlockedCount);
            return stats is null ? new PiholeResult(PiholeOutcome.RequestFailed) : new PiholeResult(PiholeOutcome.Ok, stats);
        }
        catch (Exception exception) when (IsTransport(exception) && !cancellationToken.IsCancellationRequested)
        {
            return new PiholeResult(PiholeOutcome.Unreachable);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Anything else Pi-hole's answers cause is a failed request, cached like any other, never a crash.
            return new PiholeResult(PiholeOutcome.RequestFailed);
        }
    }

    /// <summary>The most blocked domains, or null when they couldn't be had. Only the caller going away is passed on.</summary>
    private static async Task<System.Text.Json.JsonElement?> TopBlockedAsync(PiholeClient client, string? sid, CancellationToken cancellationToken)
    {
        try
        {
            var top = await client.GetTopBlockedAsync(sid, TopBlockedCount, cancellationToken);
            return top.IsSuccess ? top.Body : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Signs in and keeps the session id on <paramref name="entry"/>; the failure to return, or null when it worked.</summary>
    private async Task<PiholeResult?> SignInAsync(PiholeClient client, string password, Entry entry, CancellationToken cancellationToken)
    {
        var login = await client.LoginAsync(password, cancellationToken);
        if (login.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            // From when the refusal arrived: a slow sign-in mustn't use up part of the pause.
            entry.RefusedUntil = time.GetUtcNow() + RefusedLoginPause;
            return new PiholeResult(PiholeOutcome.CredentialsRejected);
        }

        if (!login.IsSuccess || !login.Body!.Value.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.Object)
        {
            return new PiholeResult(PiholeOutcome.RequestFailed);
        }

        if (!session.TryGetProperty("valid", out var valid) || valid.ValueKind != JsonValueKind.True)
        {
            entry.RefusedUntil = time.GetUtcNow() + RefusedLoginPause;
            return new PiholeResult(PiholeOutcome.CredentialsRejected);
        }

        // A Pi-hole without a password says the session is valid and gives no id: nothing to send then.
        entry.Sid = session.TryGetProperty("sid", out var sid) && sid.ValueKind == JsonValueKind.String &&
                    sid.GetString() is { Length: > 0 and <= MaxSidLength } text && text.All(c => c is > ' ' and < (char)127)
            ? text
            : null;
        entry.RefusedUntil = default;
        return null;
    }

    /// <summary>Ends the sessions of dropped entries, each at the address it was opened at.</summary>
    private static async Task LogoutAsync(Func<IntegrationServer, PiholeClient> clients, IReadOnlyList<Entry> dropped)
    {
        foreach (var entry in dropped)
        {
            if (entry.Sid is not { } sid)
            {
                continue;
            }

            entry.Sid = null;
            await LogoutAsync(clients(entry.Server), sid);
        }
    }

    /// <summary>Best effort, within <see cref="LogoutTimeout"/>: a Pi-hole that doesn't answer keeps the session until it expires there.</summary>
    private static async Task LogoutAsync(PiholeClient client, string sid)
    {
        using var timeout = new CancellationTokenSource(LogoutTimeout);
        try
        {
            await client.LogoutAsync(sid, timeout.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Nothing to do about it; the session expires on the Pi-hole.
        }
    }

    /// <summary>
    /// The entry for <paramref name="key"/>, pinned for this call (running or waiting) so it's never dropped underneath
    /// it, and the idle entries dropped to make room or because they're an older configuration of the same Pi-hole. A
    /// new configuration takes a free slot or the least recently used idle one; the entry is null when all are pinned.
    /// </summary>
    private (Entry? Entry, List<Entry> Dropped) Acquire(string key, IntegrationServer server)
    {
        var dropped = new List<Entry>();
        lock (_lock)
        {
            foreach (var (otherKey, other) in _entries.Where(pair => pair.Key != key && pair.Value.Users == 0 && pair.Value.Server.BaseUri == server.BaseUri).ToList())
            {
                _entries.Remove(otherKey);
                dropped.Add(other);
            }

            if (!_entries.TryGetValue(key, out var entry))
            {
                if (_entries.Count >= MaxEntries)
                {
                    var idle = _entries.Where(pair => pair.Value.Users == 0).OrderBy(pair => pair.Value.LastUsed).FirstOrDefault();
                    if (idle.Value is null)
                    {
                        return (null, dropped);
                    }

                    _entries.Remove(idle.Key);
                    dropped.Add(idle.Value);
                }

                entry = new Entry(server);
                _entries[key] = entry;
            }

            entry.Users++;
            entry.LastUsed = time.GetTimestamp();
            return (entry, dropped);
        }
    }

    /// <summary>Releases this call's pin; true when the entry was retired and this was its last call.</summary>
    private bool Unpin(Entry entry)
    {
        lock (_lock)
        {
            entry.Users--;
            return entry.Retired && entry.Users == 0;
        }
    }

    /// <summary>One entry per URL, TLS choice and password; the password only as part of a hash.</summary>
    private static string Key(IntegrationServer server, string? password) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            server.BaseUri.AbsoluteUri, server.DisableCertCheck, server.UseCustomCertificate, password is null ? "-" : "+" + password))));

    private static bool IsTransport(Exception exception) =>
        exception is HttpRequestException or OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException;

    private sealed class Entry(IntegrationServer server)
    {
        /// <summary>Where the session was opened, so it's closed at the same address with the same certificate check.</summary>
        public IntegrationServer Server { get; } = server;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public string? Sid { get; set; }

        public DateTimeOffset RefusedUntil { get; set; }

        public PiholeResult? Result { get; set; }

        public bool ResultTopBlocked { get; set; }

        public DateTimeOffset ResultAt { get; set; }

        public long LastUsed { get; set; }

        /// <summary>Calls running or waiting for this Pi-hole; only touched under the lock.</summary>
        public int Users { get; set; }

        /// <summary>No longer configured: dropped from the cache, logged out after its last call. Only touched under the lock.</summary>
        public bool Retired { get; set; }
    }
}
