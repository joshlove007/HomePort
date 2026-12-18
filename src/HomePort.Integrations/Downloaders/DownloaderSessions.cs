using System.Security.Cryptography;
using System.Text;

namespace HomePort.Integrations.Downloaders;

/// <summary>
/// What HomePort remembers between calls to the download clients, in memory only: the session it holds with an app
/// (Deluge's cookie, Transmission's session id, or just "these credentials worked" for SABnzbd and NZBGet) and a login
/// the app refused, for <see cref="RefusedLoginPause"/>, so a wrong password isn't tried again on every card refresh
/// (Transmission locks its RPC after too many failures). Each entry is keyed by a hash of the connection and the
/// credentials (<see cref="Key"/>), so changing the settings starts over at once.
/// <para>
/// Credentials that haven't worked yet are only tried by one call at a time per app (<see cref="GuardAsync"/>): the
/// others wait, then find the session or the pause the first one left. One entry and one gate per app name, and the
/// names are HomePort's own, so neither grows. Registered as a singleton.
/// </para>
/// </summary>
public sealed class DownloaderSessions(TimeProvider time) : IDisposable
{
    public static readonly TimeSpan RefusedLoginPause = TimeSpan.FromSeconds(30);

    /// <summary>The session of apps that have none of their own: the credentials worked.</summary>
    public const string Verified = "verified";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private bool _disposed;

    private sealed record Entry(string Key, string? Session, DateTimeOffset RefusedUntil);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var gate in _gates.Values)
            {
                gate.Dispose();
            }

            _gates.Clear();
        }
    }

    /// <summary>The session remembered for <paramref name="app"/> with these settings, or null.</summary>
    public string? Session(string app, string key)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(app, out var entry) && entry.Key == key ? entry.Session : null;
        }
    }

    public void Remember(string app, string key, string session)
    {
        lock (_lock)
        {
            _entries[app] = new Entry(key, session, DateTimeOffset.MinValue);
        }
    }

    /// <summary>Forgets <paramref name="session"/> (it expired), unless another call already replaced it.</summary>
    public void Forget(string app, string session)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(app, out var entry) && entry.Session == session)
            {
                _entries.Remove(app);
            }
        }
    }

    /// <summary>Whether the app refused these credentials less than <see cref="RefusedLoginPause"/> ago.</summary>
    public bool IsPaused(string app, string key)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(app, out var entry) && entry.Key == key && time.GetUtcNow() < entry.RefusedUntil;
        }
    }

    /// <summary>Notes a refusal; the pause starts now, when the answer arrived, so a slow login doesn't use it up.</summary>
    public void Refused(string app, string key)
    {
        lock (_lock)
        {
            _entries[app] = new Entry(key, null, time.GetUtcNow() + RefusedLoginPause);
        }
    }

    /// <summary>
    /// Runs <paramref name="attempt"/>, which sends credentials that haven't worked yet (or signs in), one call at a time
    /// per app: after waiting its turn a call gives up at once while the app's refusal of these credentials is fresh, and
    /// a refusal is recorded before the next call gets its turn. The attempt should look for a session again first, since
    /// the call before it may have left one.
    /// </summary>
    public async Task<DownloaderSnapshot> GuardAsync(string app, string key, Func<Task<DownloaderSnapshot>> attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var gate = Gate(app);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (IsPaused(app, key))
            {
                return DownloaderSnapshot.Refused;
            }

            var result = await attempt();
            if (result.Outcome == DownloaderOutcome.Refused)
            {
                Refused(app, key);
            }

            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// For apps that check the credentials on every call (SABnzbd, NZBGet, Transmission): once they worked, calls go
    /// straight through; until then, and after a refusal, they go through <see cref="GuardAsync"/>. A call that worked
    /// and left no session of its own (Transmission remembers its session id) leaves <see cref="Verified"/>.
    /// </summary>
    public async Task<DownloaderSnapshot> CheckedAsync(string app, string key, Func<Task<DownloaderSnapshot>> load, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(load);
        if (Session(app, key) is not null)
        {
            var result = await load();
            if (result.Outcome == DownloaderOutcome.Refused)
            {
                Refused(app, key);
            }

            return result;
        }

        return await GuardAsync(app, key, async () =>
        {
            var result = await load();
            if (result.Outcome == DownloaderOutcome.Ok && Session(app, key) is null)
            {
                Remember(app, key, Verified);
            }

            return result;
        }, cancellationToken);
    }

    /// <summary>A hash of everything that decides where and how HomePort signs in. Kept in memory only.</summary>
    public static string Key(DownloaderSettings settings, params string?[] credentials)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credentials);
        var text = string.Join('\n', [
            settings.Server()?.BaseUri.ToString() ?? string.Empty,
            settings.DisableCertCheck ? "1" : "0",
            settings.UseCustomCertificate ? "1" : "0",
            .. credentials.Select(value => value ?? string.Empty),
        ]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private SemaphoreSlim Gate(string app)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_gates.TryGetValue(app, out var gate))
            {
                _gates[app] = gate = new SemaphoreSlim(1, 1);
            }

            return gate;
        }
    }
}
