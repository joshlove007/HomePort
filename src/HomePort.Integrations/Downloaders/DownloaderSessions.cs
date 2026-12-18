using System.Security.Cryptography;
using System.Text;

namespace HomePort.Integrations.Downloaders;

/// <summary>
/// What HomePort remembers between calls to the download clients, in memory only: the session it holds with an app
/// (Deluge's cookie, Transmission's session id) and a login the app refused, for <see cref="RefusedLoginPause"/>, so
/// a wrong password isn't tried again on every card refresh (Transmission locks its RPC after too many failures).
/// Each entry is keyed by a hash of the connection and the credentials (<see cref="Key"/>), so changing the settings
/// starts over at once. One entry per app name, and the names are HomePort's own, so it never grows. Registered as a
/// singleton.
/// </summary>
public sealed class DownloaderSessions(TimeProvider time)
{
    public static readonly TimeSpan RefusedLoginPause = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed record Entry(string Key, string? Session, DateTimeOffset RefusedUntil);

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
}
