using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HomePort.Integrations.UniFi;

/// <summary>How a call to the controller went.</summary>
public enum UnifiOutcome
{
    Ok,

    /// <summary>The configured URL isn't a usable http(s) URL.</summary>
    BadUrl,

    /// <summary>The controller refused the user name or password.</summary>
    CredentialsRejected,

    /// <summary>Signed in, but the call itself failed (non-2xx, not JSON, or an invalid site name).</summary>
    RequestFailed,

    /// <summary>Asked for something only classic controllers have (the site list) from a UniFi OS console.</summary>
    NotOnUnifiOs,

    /// <summary>The controller couldn't be reached (connection, TLS or timeout).</summary>
    Unreachable,
}

/// <summary>The result of a call: the outcome, the controller's JSON when it worked, and the kind of controller if known.</summary>
public sealed record UnifiResult(UnifiOutcome Outcome, JsonElement? Body = null, bool? UnifiOs = null);

/// <summary>A controller's sign-in. The password is only used to sign in and to tell configurations apart (hashed).</summary>
public sealed record UnifiCredentials(string Username, string Password);

/// <summary>
/// Signs in to UniFi controllers and keeps their sessions in memory (never in the browser), one per configured
/// controller: at most <see cref="MaxControllers"/>. The least recently used idle one makes room for a new one; one
/// with calls running or waiting is never dropped, and while all are busy a new controller is refused. A session is
/// reused until the controller answers 401, then HomePort signs in again once. Each controller's calls (connection
/// tests included) run one at a time and the last answer is reused for <see cref="ResultLifetime"/>, so however many
/// people (or other sites) load the card, the controller sees at most one call per few seconds. Registered as a singleton.
/// </summary>
public sealed class UnifiConnections(TimeProvider time)
{
    public const int MaxControllers = 4;

    public static readonly TimeSpan ResultLifetime = TimeSpan.FromSeconds(10);

    /// <summary>Even a session the controller still accepts is replaced after this long.</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How many controllers have a cached session or result.</summary>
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
    /// <c>stat/health</c> for <paramref name="site"/> (UniFi OS always uses <c>default</c>). With
    /// <paramref name="fresh"/> (connection tests) the call still waits its turn, but signs in on its own and nothing
    /// cached is used or kept.
    /// </summary>
    public Task<UnifiResult> GetHealthAsync(UnifiClient client, IntegrationServer server, UnifiCredentials credentials, string site, bool fresh, CancellationToken cancellationToken) =>
        CallAsync(client, server, credentials, "health:" + site, fresh,
            unifiOs => unifiOs ? $"api/s/{UnifiSettings.DefaultSite}/stat/health"
                : UnifiSettings.IsValidSite(site) ? $"api/s/{site}/stat/health"
                : null,
            _ => UnifiOutcome.RequestFailed,
            cancellationToken);

    /// <summary><c>/api/self/sites</c>, classic controllers only. Never cached.</summary>
    public Task<UnifiResult> GetSitesAsync(UnifiClient client, IntegrationServer server, UnifiCredentials credentials, CancellationToken cancellationToken) =>
        CallAsync(client, server, credentials, "sites", fresh: true,
            unifiOs => unifiOs ? null : "api/self/sites",
            unifiOs => unifiOs ? UnifiOutcome.NotOnUnifiOs : UnifiOutcome.RequestFailed,
            cancellationToken);

    private async Task<UnifiResult> CallAsync(
        UnifiClient client, IntegrationServer server, UnifiCredentials credentials, string what, bool fresh,
        Func<bool, string?> pathFor, Func<bool, UnifiOutcome> noPath, CancellationToken cancellationToken)
    {
        if (Acquire(Key(server, credentials)) is not { } entry)
        {
            // Every slot is in use by a call that's running or waiting: refuse rather than drop one of them.
            return new UnifiResult(UnifiOutcome.RequestFailed);
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                if (fresh)
                {
                    // A connection test: one at a time with the controller's other calls, but its own session and no cache.
                    return await RunAsync(client, credentials, new Entry(), pathFor, noPath, cancellationToken);
                }

                var now = time.GetUtcNow();
                if (entry.Result is { } cached && entry.ResultFor == what && now - entry.ResultAt < ResultLifetime)
                {
                    return cached;
                }

                var result = await RunAsync(client, credentials, entry, pathFor, noPath, cancellationToken);
                (entry.Result, entry.ResultFor, entry.ResultAt) = (result, what, time.GetUtcNow());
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

    private async Task<UnifiResult> RunAsync(
        UnifiClient client, UnifiCredentials credentials, Entry entry, Func<bool, string?> pathFor, Func<bool, UnifiOutcome> noPath, CancellationToken cancellationToken)
    {
        try
        {
            var reused = entry.Session is not null && time.GetUtcNow() - entry.SessionAt < SessionLifetime;
            if (!reused && !await SignInAsync(client, credentials, entry, cancellationToken))
            {
                return new UnifiResult(UnifiOutcome.CredentialsRejected);
            }

            var session = entry.Session!;
            if (pathFor(session.UnifiOs) is not { } path)
            {
                return new UnifiResult(noPath(session.UnifiOs), UnifiOs: session.UnifiOs);
            }

            var reply = await client.GetAsync(session, path, cancellationToken);
            if (reply.Status == System.Net.HttpStatusCode.Unauthorized && reused)
            {
                // The controller forgot the session (restart, expiry): sign in again, once.
                if (!await SignInAsync(client, credentials, entry, cancellationToken))
                {
                    return new UnifiResult(UnifiOutcome.CredentialsRejected);
                }

                session = entry.Session!;
                reply = await client.GetAsync(session, path, cancellationToken);
            }

            return reply.IsSuccess
                ? new UnifiResult(UnifiOutcome.Ok, reply.Body, session.UnifiOs)
                : new UnifiResult(UnifiOutcome.RequestFailed, UnifiOs: session.UnifiOs);
        }
        catch (Exception exception) when (IsTransport(exception) && !cancellationToken.IsCancellationRequested)
        {
            entry.Session = null;
            return new UnifiResult(UnifiOutcome.Unreachable);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Anything else the controller's answers cause is a failed request, cached like any other, never a crash.
            return new UnifiResult(UnifiOutcome.RequestFailed, UnifiOs: entry.Session?.UnifiOs);
        }
    }

    private async Task<bool> SignInAsync(UnifiClient client, UnifiCredentials credentials, Entry entry, CancellationToken cancellationToken)
    {
        entry.Session = null;
        UnifiProbe probe;
        try
        {
            probe = await client.ProbeAsync(cancellationToken);
        }
        catch (Exception exception) when (IsTransport(exception) && !cancellationToken.IsCancellationRequested)
        {
            // As the spec describes: when the probe fails, try the classic sign-in anyway.
            probe = UnifiProbe.Classic;
        }

        entry.Session = await client.LoginAsync(probe, credentials.Username, credentials.Password, cancellationToken);
        entry.SessionAt = time.GetUtcNow();
        return entry.Session is not null;
    }

    /// <summary>
    /// The controller's entry, pinned for this call (running or waiting) so it's never dropped underneath it. A new
    /// controller takes a free slot or the least recently used idle one; null when all are pinned.
    /// </summary>
    private Entry? Acquire(string key)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                if (_entries.Count >= MaxControllers)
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
    private static string Key(IntegrationServer server, UnifiCredentials credentials) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            server.BaseUri.AbsoluteUri, server.DisableCertCheck, server.UseCustomCertificate, credentials.Username, credentials.Password))));

    private static bool IsTransport(Exception exception) =>
        exception is HttpRequestException or OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException;

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public UnifiSession? Session { get; set; }

        public DateTimeOffset SessionAt { get; set; }

        public UnifiResult? Result { get; set; }

        public string? ResultFor { get; set; }

        public DateTimeOffset ResultAt { get; set; }

        public long LastUsed { get; set; }

        /// <summary>Calls running or waiting for this controller; only touched under the lock.</summary>
        public int Users { get; set; }
    }
}
