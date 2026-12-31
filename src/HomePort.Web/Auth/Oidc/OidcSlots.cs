using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Which of its few cookies a new attempt goes in (<see cref="OidcPending"/>), so attempts in two tabs don't overwrite each
/// other and one browser never holds more than <see cref="Count"/>: the next takes the oldest one's place. They take turns
/// per session, and signed-out browsers share one turn: a page can't see those cookies, which only go to the OIDC routes.
/// </summary>
internal sealed class OidcSlots(IMemoryCache cache)
{
    public const int Count = 5;

    // As long as a cookie lives, so a session's turn outlasts every cookie it chose.
    private static readonly TimeSpan Remember = OidcPending.KeepFor;

    private readonly Lock _lock = new();
    private int _signedOut;

    public int Next(string? sessionId)
    {
        lock (_lock)
        {
            if (sessionId is null)
            {
                return _signedOut = (_signedOut + 1) % Count;
            }

            var slot = cache.TryGetValue((typeof(OidcSlots), sessionId), out int last) ? (last + 1) % Count : 0;
            cache.Set((typeof(OidcSlots), sessionId), slot, Remember);
            return slot;
        }
    }
}
