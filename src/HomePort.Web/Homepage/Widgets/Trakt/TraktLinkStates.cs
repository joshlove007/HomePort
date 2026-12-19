using System.Collections.Concurrent;

namespace HomePort.Web.Homepage.Widgets.Trakt;

/// <summary>
/// The states of the Trakt links started in the last <see cref="TraktOAuth.LinkLifetime"/>, so each is used once: a
/// callback consumes its state atomically, and a replayed cookie or a second callback racing the first finds it gone.
/// In memory only; a restart just means starting the link again.
/// </summary>
internal sealed class TraktLinkStates(TimeProvider time)
{
    /// <summary>Far more than any admin starts at once; past it the oldest go first.</summary>
    public const int MaxPending = 100;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _pending = new(StringComparer.Ordinal);

    public void Issue(string state)
    {
        var now = time.GetUtcNow();
        foreach (var (old, until) in _pending.Where(entry => entry.Value <= now).ToList())
        {
            _pending.TryRemove(new KeyValuePair<string, DateTimeOffset>(old, until));
        }

        foreach (var (old, _) in _pending.OrderBy(entry => entry.Value).Take(Math.Max(0, _pending.Count - MaxPending + 1)).ToList())
        {
            _pending.TryRemove(old, out _);
        }

        _pending[state] = now + TraktOAuth.LinkLifetime;
    }

    /// <summary>True once for a state that was issued and hasn't run out; false for any other, or the same one again.</summary>
    public bool TryConsume(string state) => _pending.TryRemove(state, out var until) && time.GetUtcNow() < until;
}