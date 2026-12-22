using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>What the tab editor's sign-in check saw, after the Admin opened the app from it.</summary>
internal enum AppSignInState
{
    /// <summary>No sign-in hand-off for this session since the check started (yet), or one still going on.</summary>
    Waiting,

    /// <summary>HomePort issued a one-time code for the app, but the app's address never redeemed it.</summary>
    HandedOver,

    /// <summary>The app's address redeemed a code: the host cookie is set and the person is signed in there.</summary>
    SignedIn,

    /// <summary>The app kept sending the browser back to sign in (<see cref="GateSignInLoops"/>).</summary>
    Loops,
}

/// <summary>
/// The tab editor's live sign-in check for an app with an address of its own (docs/gate.md "HomePort bar and app
/// addresses"), one per check. It adds no mechanism of its own: the Admin opens the app from the editor in a new browser
/// tab, and this reads what the gate already records for the Admin's session, the host-cookie handshake's one-time codes
/// (<see cref="GateHandshake"/>) and the sign-in loop detection (<see cref="GateSignInLoops"/>), once a second.
/// </summary>
internal sealed class AppSignInCheck(int appId, string sessionId, DateTimeOffset since)
{
    /// <summary>How long the editor keeps looking after the app was opened.</summary>
    public static readonly TimeSpan WatchFor = TimeSpan.FromSeconds(45);

    /// <summary>The newest code still unused this long after it was issued didn't reach the app's address.</summary>
    public static readonly TimeSpan HandOverTakes = TimeSpan.FromSeconds(10);

    /// <summary>How long the newest code must stay redeemed, with no newer one asked for, before it counts as signed in.</summary>
    public static readonly TimeSpan SettleFor = TimeSpan.FromSeconds(3);

    // The newest code, and when this check first saw it redeemed.
    private string? _redeemed;
    private DateTimeOffset _redeemedSeen;

    /// <summary>The state now; <paramref name="now"/> is the time of this read.</summary>
    public async Task<AppSignInState> ReadAsync(HomePortDb db, GateSignInLoops loops, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (loops.IsLooping(appId, sessionId))
        {
            return AppSignInState.Loops;
        }

        // A code is good for CodeLifetime from when it's issued, so one issued since the check started expires after this.
        var issuedSince = (since + GateHandshake.CodeLifetime).UtcDateTime;
        var codes = await db.GateHandshakeCodes.AsNoTracking()
            .Where(c => c.AppId == appId && c.SessionId == sessionId && c.Expires >= issuedSince)
            .Select(c => new { c.Id, c.Expires, c.Used })
            .ToListAsync(cancellationToken);
        if (codes.Count == 0)
        {
            return AppSignInState.Waiting;
        }

        var newest = codes.MaxBy(c => c.Expires)!;
        if (!newest.Used)
        {
            _redeemed = null;
            var issued = new DateTimeOffset(DateTime.SpecifyKind(newest.Expires, DateTimeKind.Utc)) - GateHandshake.CodeLifetime;
            return now - issued >= HandOverTakes ? AppSignInState.HandedOver : AppSignInState.Waiting;
        }

        // A loop redeems its first code too, then keeps asking for new ones until the loop check notices: only the newest
        // code, seen redeemed and left alone for a moment, means the cookie stuck.
        if (_redeemed != newest.Id)
        {
            (_redeemed, _redeemedSeen) = (newest.Id, now);
        }

        return now - _redeemedSeen >= SettleFor ? AppSignInState.SignedIn : AppSignInState.Waiting;
    }
}