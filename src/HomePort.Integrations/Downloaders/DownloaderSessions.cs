using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace HomePort.Integrations.Downloaders;

/// <summary>
/// What HomePort remembers between calls to the download clients, in memory only: the session it holds with an app
/// (Deluge's cookie, Transmission's session id, or just "these credentials worked" for SABnzbd and NZBGet) and the
/// logins the app refused, for <see cref="RefusedLoginPause"/>, so a wrong password isn't tried again on every card
/// refresh (Transmission locks its RPC after too many failures). Everything is keyed by a hash of the connection and the
/// credentials (<see cref="Key"/>), so changing the settings starts over at once. There's one session per app name
/// (only the current credentials matter, and the names are HomePort's own), and one refusal per app and key, so an
/// attempt with old credentials that finishes late can't clear or overwrite the pause of the current ones. Refusals
/// are dropped once their pause is over, and at most <see cref="MaxRefusals"/> are kept.
/// <para>
/// Every call that sends credentials goes through one attempt per app and key at a time (<see cref="GuardAsync"/>):
/// calls that arrive meanwhile share its result instead of sending the credentials again, and wait for it at most
/// <see cref="WaitLimit"/>. Registered as a singleton.
/// </para>
/// </summary>
public sealed class DownloaderSessions(TimeProvider time, IOptions<IntegrationHttpOptions>? options = null)
{
    public static readonly TimeSpan RefusedLoginPause = TimeSpan.FromSeconds(30);

    /// <summary>The most refusals remembered at once; the ones whose pause ends first go first.</summary>
    public const int MaxRefusals = 64;

    /// <summary>The session of apps that have none of their own: the credentials worked.</summary>
    public const string Verified = "verified";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string Key, string Session)> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string App, string Key), DateTimeOffset> _refusals = [];
    private readonly ConcurrentDictionary<(string App, string Key), Lazy<Task<DownloaderSnapshot>>> _attempts = new();

    /// <summary>The longest a call waits for a shared attempt: the integrations' request timeout.</summary>
    public TimeSpan WaitLimit { get; } = IntegrationHttp.ClampTimeout(options?.Value.RequestTimeout);

    /// <summary>The session remembered for <paramref name="app"/> with these settings, or null.</summary>
    public string? Session(string app, string key)
    {
        lock (_lock)
        {
            return _sessions.TryGetValue(app, out var entry) && entry.Key == key ? entry.Session : null;
        }
    }

    /// <summary>Remembers a session that worked; it ends the pause of these credentials only.</summary>
    public void Remember(string app, string key, string session)
    {
        lock (_lock)
        {
            _sessions[app] = (key, session);
            _refusals.Remove((app, key));
        }
    }

    /// <summary>Forgets <paramref name="session"/> (it expired), unless another call already replaced it.</summary>
    public void Forget(string app, string session)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(app, out var entry) && entry.Session == session)
            {
                _sessions.Remove(app);
            }
        }
    }

    /// <summary>Whether the app refused these credentials less than <see cref="RefusedLoginPause"/> ago.</summary>
    public bool IsPaused(string app, string key)
    {
        lock (_lock)
        {
            return _refusals.TryGetValue((app, key), out var until) && time.GetUtcNow() < until;
        }
    }

    /// <summary>
    /// Notes a refusal of these credentials; the pause starts now, when the answer arrived, so a slow login doesn't use
    /// it up. Their session, if they had one, is forgotten; other credentials' sessions and pauses stay as they are.
    /// </summary>
    public void Refused(string app, string key)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            foreach (var over in _refusals.Where(refusal => refusal.Value <= now).Select(refusal => refusal.Key).ToList())
            {
                _refusals.Remove(over);
            }

            _refusals[(app, key)] = now + RefusedLoginPause;
            while (_refusals.Count > MaxRefusals)
            {
                _refusals.Remove(_refusals.MinBy(refusal => refusal.Value).Key);
            }

            if (_sessions.TryGetValue(app, out var entry) && entry.Key == key)
            {
                _sessions.Remove(app);
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="attempt"/>, which sends credentials (or signs in), at most once at a time for this app and
    /// key: a call that arrives while one runs shares its result. A refusal is recorded before the result is handed out,
    /// and a fresh one answers at once. The attempt runs for everyone, so it gets no caller's cancellation (the client's
    /// timeouts bound it); each caller stops waiting when it's cancelled or after <see cref="WaitLimit"/>, which is
    /// answered like an app that couldn't be reached (<see cref="HttpRequestException"/>).
    /// </summary>
    public async Task<DownloaderSnapshot> GuardAsync(
        string app, string key, Func<CancellationToken, Task<DownloaderSnapshot>> attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (IsPaused(app, key))
        {
            return DownloaderSnapshot.Refused;
        }

        var id = (app, key);
        var shared = _attempts.GetOrAdd(id, _ => new Lazy<Task<DownloaderSnapshot>>(() => RunAsync(id, attempt)));
        try
        {
            return await shared.Value.WaitAsync(WaitLimit, time, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new HttpRequestException("The app didn't answer in time.", exception);
        }
    }

    /// <summary>
    /// For apps that check the credentials on every call (SABnzbd, NZBGet, Transmission). Every call goes through
    /// <see cref="GuardAsync"/>, even once the credentials worked: if they stop working (the password was changed in the
    /// app), the calls that were already on their way share the one that finds out, instead of each sending the old
    /// password. A call that worked and left no session of its own (Transmission remembers its session id) leaves
    /// <see cref="Verified"/>.
    /// </summary>
    public Task<DownloaderSnapshot> CheckedAsync(
        string app, string key, Func<CancellationToken, Task<DownloaderSnapshot>> load, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(load);
        return GuardAsync(app, key, async token =>
        {
            var result = await load(token);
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

    /// <summary>The shared attempt: checks the pause again, records a refusal, and leaves the table when it's done.</summary>
    private async Task<DownloaderSnapshot> RunAsync((string App, string Key) id, Func<CancellationToken, Task<DownloaderSnapshot>> attempt)
    {
        try
        {
            // Yield first, so the attempt never runs inside GetOrAdd's caller and is in the table before it can finish.
            await Task.Yield();
            if (IsPaused(id.App, id.Key))
            {
                return DownloaderSnapshot.Refused;
            }

            var result = await attempt(CancellationToken.None);
            if (result.Outcome == DownloaderOutcome.Refused)
            {
                Refused(id.App, id.Key);
            }

            return result;
        }
        finally
        {
            _attempts.TryRemove(id, out _);
        }
    }
}
