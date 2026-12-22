using System.Collections.Concurrent;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Sign-in loops, per app. A signed-in browser that a gated app keeps sending back to sign in never got the sign-in on
/// the app's host: the Organizr cookie didn't arrive there, or the handshake's cookie didn't stick (an app inside a frame
/// of another site, a port the handshake doesn't return to). The sign-in page notes every signed-in trip back from an
/// app, and the handshake every code asked for within a minute of redeeming one; the <see cref="LoopAfter"/>th within
/// <see cref="Window"/> for one session is a loop. They then show a card instead of sending the browser round again, and
/// Admin > Gate shows "Sign-in loops" on the app for <see cref="ShownFor"/>.
/// </summary>
internal sealed class GateSignInLoops(TimeProvider time)
{
    /// <summary>A few trips, so several tabs of one app opening at once (a restored browser) don't count as a loop.</summary>
    public const int LoopAfter = 4;

    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ShownFor = TimeSpan.FromHours(1);

    private const int MaxTracked = 1000;

    private readonly ConcurrentDictionary<(int AppId, string SessionId), Trips> _trips = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _loops = new();

    /// <summary>Notes one trip to sign in for the app; true when it makes a loop.</summary>
    public bool Note(int appId, string sessionId)
    {
        var now = time.GetUtcNow();
        if (_trips.Count >= MaxTracked)
        {
            foreach (var old in _trips.Where(pair => now - pair.Value.Since >= Window))
            {
                _trips.TryRemove(old.Key, out _);
            }
        }

        var trips = _trips.AddOrUpdate((appId, sessionId), _ => new Trips(now, 1),
            (_, current) => now - current.Since < Window ? current with { Count = current.Count + 1 } : new Trips(now, 1));
        if (trips.Count < LoopAfter)
        {
            return false;
        }

        _loops[appId] = now;
        return true;
    }

    /// <summary>Whether this session's trips to sign in for the app make a loop right now.</summary>
    public bool IsLooping(int appId, string sessionId) =>
        _trips.TryGetValue((appId, sessionId), out var trips) && trips.Count >= LoopAfter && time.GetUtcNow() - trips.Since < Window;

    /// <summary>When the app last looped, within the last <see cref="ShownFor"/>; else null.</summary>
    public DateTimeOffset? LastLoop(int appId) =>
        _loops.TryGetValue(appId, out var at) && time.GetUtcNow() - at < ShownFor ? at : null;

    /// <summary>The app's settings changed: an old loop says nothing about them.</summary>
    public void Forget(int appId)
    {
        _loops.TryRemove(appId, out _);
        foreach (var key in _trips.Keys.Where(key => key.AppId == appId))
        {
            _trips.TryRemove(key, out _);
        }
    }

    private sealed record Trips(DateTimeOffset Since, int Count);
}
