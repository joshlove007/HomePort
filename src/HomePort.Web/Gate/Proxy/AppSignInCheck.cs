using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>What the tab editor's sign-in check saw, after the Admin opened the app from it.</summary>
internal enum AppSignInState
{
    /// <summary>No sign-in hand-off for this session since the check started (yet).</summary>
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
/// addresses"). It adds no mechanism of its own: the Admin opens the app from the editor in a new browser tab, and this
/// reads what the gate already records for the Admin's session, the host-cookie handshake's one-time codes
/// (<see cref="GateHandshake"/>) and the sign-in loop detection (<see cref="GateSignInLoops"/>).
/// </summary>
internal static class AppSignInCheck
{
    /// <summary>How long the editor keeps looking after the app was opened.</summary>
    public static readonly TimeSpan WatchFor = TimeSpan.FromSeconds(45);

    /// <summary>A code still unused this long after it was issued didn't reach the app's address.</summary>
    public static readonly TimeSpan HandOverTakes = TimeSpan.FromSeconds(10);

    /// <summary>The state of <paramref name="sessionId"/> on app <paramref name="appId"/> since <paramref name="since"/>.</summary>
    public static async Task<AppSignInState> ReadAsync(HomePortDb db, GateSignInLoops loops, int appId, string sessionId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        if (loops.IsLooping(appId, sessionId))
        {
            return AppSignInState.Loops;
        }

        // A code is good for CodeLifetime from when it's issued, so one issued since the check started expires after this.
        var issuedSince = (since + GateHandshake.CodeLifetime).UtcDateTime;
        var codes = await db.GateHandshakeCodes.AsNoTracking()
            .Where(c => c.AppId == appId && c.SessionId == sessionId && c.Expires >= issuedSince)
            .Select(c => c.Used)
            .ToListAsync(cancellationToken);
        return codes.Contains(true) ? AppSignInState.SignedIn
            : codes.Count > 0 ? AppSignInState.HandedOver
            : AppSignInState.Waiting;
    }
}
