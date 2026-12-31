using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Which of its few cookies a new attempt goes in (<see cref="OidcPending"/>), so attempts in two tabs don't overwrite each
/// other and one browser never holds more than <see cref="Count"/>: the next takes the oldest one's place. A start below
/// the cookies' path (every signed-out one) sees which are free. The others (a link, a confirmation, a re-check) can't, but
/// have a session, and take turns per session.
/// </summary>
internal sealed class OidcSlots(IMemoryCache cache)
{
    /// <summary>With <see cref="OidcPending.LongestReturnUrl"/>, this keeps a browser's cookies well below what a reverse proxy accepts.</summary>
    public const int Count = 4;

    // As long as a cookie lives, so a session's turn outlasts every cookie it chose.
    private static readonly TimeSpan Remember = OidcPending.KeepFor;

    private readonly Lock _lock = new();
    private int _signedOut;

    public int Next(HttpContext http)
    {
        var started = http.Request.Path.StartsWithSegments(OidcPending.CookiePath)
            ? Enumerable.Range(0, Count).Select(slot => OidcPending.StartedIn(http, slot)).ToArray()
            : null;
        var sessionId = CurrentUser.From(http).SessionId;
        lock (_lock)
        {
            // Tabs that start at the same moment don't see each other's cookie yet, so signed-out starts take turns too.
            var turn = sessionId is null ? _signedOut = (_signedOut + 1) % Count
                : cache.TryGetValue((typeof(OidcSlots), sessionId), out int last) ? (last + 1) % Count : 0;
            var slot = started is null ? turn : Enumerable.Range(0, Count).Select(i => (turn + i) % Count).MinBy(i => started[i] ?? long.MinValue);
            if (sessionId is not null)
            {
                cache.Set((typeof(OidcSlots), sessionId), slot, Remember);
            }

            return slot;
        }
    }
}
