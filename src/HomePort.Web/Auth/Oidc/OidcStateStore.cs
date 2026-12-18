using System.Collections.Concurrent;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The states of sign-ins HomePort started and hasn't finished. The state cookie alone could be replayed with a fresh
/// code, so the callback also has to take the state out of here, which works once. In memory: a restart just means
/// people who were mid sign-in start again.
/// </summary>
internal sealed class OidcStateStore(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pending = new(StringComparer.Ordinal);

    public void Add(string state, TimeSpan keepFor)
    {
        var now = time.GetUtcNow();
        // Forget abandoned sign-ins as new ones start, so the set stays small.
        foreach (var (old, expires) in _pending)
        {
            if (expires <= now)
            {
                _pending.TryRemove(old, out _);
            }
        }

        _pending[state] = now + keepFor;
    }

    /// <summary>True exactly once for a state that was added and hasn't expired.</summary>
    public bool TryConsume(string state) =>
        _pending.TryRemove(state, out var expires) && expires > time.GetUtcNow();
}
