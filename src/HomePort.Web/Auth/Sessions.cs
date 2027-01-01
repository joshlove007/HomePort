using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Server-side sessions behind the HomePort cookie. The cookie names a <see cref="Session"/> row; every request checks
/// that row and reads the user's current group from the database, so revocation and group changes apply at once.
/// </summary>
internal static class Sessions
{
    /// <summary>
    /// Records a new session for <paramref name="user"/> and issues the cookie. Sign-in flows call this after checking
    /// credentials, then <see cref="SignInHooks.RunSignedInAsync"/>. A sign-in's <paramref name="audit"/> entry, when
    /// given, is written in the same save and names the session (<see cref="AuditEntry.SessionId"/>).
    /// <paramref name="passwordExpires"/> is when the directory said the password expires, if it said;
    /// <paramref name="describe"/> fills in what the sign-in knows about the session before it's saved.
    /// </summary>
    public static async Task<Session> StartAsync(
        HttpContext context, User user, TimeSpan lifetime, AuditEntry? audit = null, DateTime? passwordExpires = null, Action<Session>? describe = null, Func<Task>? check = null)
    {
        var db = context.RequestServices.GetRequiredService<HomePortDb>();
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var userAgent = context.Request.Headers.UserAgent.ToString();
        var session = new Session
        {
            Id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)),
            UserId = user.Id,
            Created = now,
            Expires = now + lifetime,
            LastSeen = now,
            IpAddress = context.Connection.RemoteIpAddress?.ToString(),
            UserAgent = userAgent.Length > 500 ? userAgent[..500] : userAgent,
            PasswordExpires = passwordExpires,
        };
        describe?.Invoke(session);
        // Serializable takes the write lock first, so nothing the check read changes before the session is saved.
        await using (var transaction = check is null ? null : await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted))
        {
            if (check is not null)
            {
                await check();
            }

            db.Sessions.Add(session);
            if (audit is not null)
            {
                audit.SessionId = session.Id;
                db.AuditLog.Add(audit);
            }

            await db.SaveChangesAsync(context.RequestAborted);
            if (transaction is not null)
            {
                await transaction.CommitAsync(context.RequestAborted);
            }
        }

        // Signing in again from behind the lock screen replaces the locked session.
        if (ScreenLock.LockedSessionId(context) is { } locked)
        {
            await db.Sessions.Where(s => s.Id == locked).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), context.RequestAborted);
            db.AccessChanged();
        }

        var principal = CreatePrincipal(user.Id, user.Username, user.GroupId, session.Id);
        await context.SignInAsync(
            AuthSetup.Scheme,
            principal,
            new AuthenticationProperties { IsPersistent = true });
        await Oidc.OidcChooser.StartedAsync(context, session);

        // The rest of this request (the signed-in hooks) sees the new session.
        context.User = principal;
        return session;
    }

    /// <summary>Runs the signing-out hooks (<see cref="SignInHooks"/>), then revokes the caller's session and clears the cookie.</summary>
    public static async Task EndAsync(HttpContext context)
    {
        var caller = CurrentUser.From(context);
        var db = context.RequestServices.GetRequiredService<HomePortDb>();
        var user = caller.Id is { } id ? await db.Users.FindAsync([id], context.RequestAborted) : null;
        await context.RequestServices.GetRequiredService<SignInHooks>().RunSigningOutAsync(context, user, context.RequestAborted);

        // Signing out from behind the lock screen ends the locked session.
        if ((caller.SessionId ?? ScreenLock.LockedSessionId(context)) is { } sessionId)
        {
            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), context.RequestAborted);
            db.AccessChanged();
        }

        await context.SignOutAsync(AuthSetup.Scheme);
    }

    /// <summary>Cookie validation hook: rejects revoked, expired, locked or disabled sessions and refreshes the group.</summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var sessionId = context.Principal?.FindFirstValue(HomePortClaims.SessionId);
        var services = context.HttpContext.RequestServices;
        var db = services.GetRequiredService<HomePortDb>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

        // One read decides both, so an unlock between two reads can't make a usable session look gone.
        var snapshot = sessionId is null ? default : await ReadAsync(db, sessionId, now, context.HttpContext.RequestAborted);
        if (snapshot.Active is not { } active)
        {
            context.RejectPrincipal();
            // A locked screen keeps its cookie, so the password can unlock it again.
            if (snapshot.Locked is not null)
            {
                ScreenLock.Note(context.HttpContext, sessionId!);
            }
            else
            {
                await Oidc.OidcChooser.RefusedAsync(context.HttpContext, sessionId);
                await context.HttpContext.SignOutAsync(AuthSetup.Scheme);
            }

            return;
        }

        context.ReplacePrincipal(CreatePrincipal(active.UserId, active.Username, active.GroupId, sessionId!));
        if (!SessionCookie.IsUnattended(context.Request))
        {
            Touch(services, sessionId!, active, now);
        }
    }

    /// <summary>Notes that the session was just used (<see cref="SessionTouches"/> writes it later; this never waits).</summary>
    internal static void Touch(IServiceProvider services, string sessionId, ActiveSession active, DateTime now) =>
        services.GetRequiredService<SessionTouches>().Touch(sessionId, active.LastSeen, now);

    /// <summary>
    /// The session and its user's current group, or null when it's revoked, expired, unknown, behind the lock screen
    /// (<see cref="ScreenLock"/>), or the user is locked or disabled.
    /// </summary>
    internal static async Task<ActiveSession?> FindActiveAsync(HomePortDb db, string sessionId, DateTime now, CancellationToken cancellationToken) =>
        (await ReadAsync(db, sessionId, now, cancellationToken)).Active;

    /// <summary>Who is behind the active ones of <paramref name="sessionIds"/>, by id and by the same rules, a few hundred per query.</summary>
    internal static async Task<IReadOnlyDictionary<string, Gate.ForwardAuthIdentity>> FindActiveAsync(
        HomePortDb db, IReadOnlyCollection<string> sessionIds, DateTime now, CancellationToken cancellationToken)
    {
        var active = new Dictionary<string, Gate.ForwardAuthIdentity>(StringComparer.Ordinal);
        var ahead = new List<(string Id, DateTime Created)>();
        var upTo = now + ClockAhead.Slack;
        foreach (var ids in sessionIds.Chunk(500))
        {
            var rows = await db.Sessions.AsNoTracking()
                .Where(s => ids.Contains(s.Id) && !s.Revoked && s.Expires > now && (s.Created > upTo || (!s.ScreenLocked && !s.User!.Locked && !s.User.Disabled)))
                .Select(s => new
                {
                    s.Id, s.Created, s.UserId, s.User!.Username, s.User.Email, s.User.GroupId,
                    GroupName = db.Groups.Where(g => g.Id == s.User.GroupId).Select(g => g.Name).FirstOrDefault(),
                })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (StartedAhead(row.Id, row.Created, now))
                {
                    ahead.Add((row.Id, row.Created));
                    continue;
                }

                active[row.Id] = new Gate.ForwardAuthIdentity(row.UserId, row.Username, row.Email, row.GroupId, row.GroupName) { SessionId = row.Id };
            }
        }

        await EndRefusedAsync(db, ahead, cancellationToken);
        return active;
    }

    /// <summary>
    /// The session as one read of its row and user finds it: <see cref="SessionSnapshot.Active"/> when usable (as
    /// <see cref="FindActiveAsync"/>), <see cref="SessionSnapshot.Locked"/> when only the lock screen stands in the way,
    /// neither when it's revoked, expired, unknown, started ahead (which also ends it, <see cref="EndRefusedAsync"/>), or the user is locked or disabled.
    /// </summary>
    internal static async Task<SessionSnapshot> ReadAsync(HomePortDb db, string sessionId, DateTime now, CancellationToken cancellationToken)
    {
        var row = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.UserId, s.Revoked, s.ScreenLocked, s.Created, s.Expires, s.LastSeen, s.User!.Username, s.User.GroupId, s.User.Locked, s.User.Disabled })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null || row.Revoked || row.Expires <= now)
        {
            return default;
        }

        if (StartedAhead(sessionId, row.Created, now))
        {
            await EndRefusedAsync(db, [(sessionId, row.Created)], cancellationToken);
            return default;
        }

        if (row.Locked || row.Disabled)
        {
            return default;
        }

        var session = new ActiveSession(row.UserId, row.Username, row.GroupId, row.LastSeen, row.Expires);
        return row.ScreenLocked ? new SessionSnapshot(null, session) : new SessionSnapshot(session, null);
    }

    /// <summary>
    /// Ends the sessions that started while the clock ran ahead (<see cref="ClockAhead"/>): nothing can be said to have
    /// happened since they began, so the person signs in again. One that's used is refused
    /// and ended there and then (<see cref="ReadAsync"/>); this ends the ones nobody used, before the clock caught up. Returns how many ended.
    /// </summary>
    internal static Task<int> EndAheadAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken) =>
        AheadSessions.EndAsync(db, now, null, cancellationToken);

    // Refused for starting ahead, but not saved as ended yet: the read was part of a change that may be undone, or the
    // database was busy. Kept so the clock catching up doesn't let them back in; the next read saves it.
    private static readonly ConcurrentDictionary<(string Id, DateTime Created), bool> _refused = new();

    private static bool StartedAhead(string sessionId, DateTime created, DateTime now) =>
        ClockAhead.IsAhead(created, now) || _refused.ContainsKey((sessionId, created));

    /// <summary>Ends the sessions a read just refused for starting ahead, so they stay refused once the clock caught up. A busy database doesn't fail the read.</summary>
    private static async Task EndRefusedAsync(HomePortDb db, List<(string Id, DateTime Created)> ahead, CancellationToken cancellationToken)
    {
        if (ahead.Count == 0)
        {
            return;
        }

        var first = false;
        foreach (var session in ahead)
        {
            first |= _refused.TryAdd(session, true);
        }

        if (first)
        {
            // At once, in case it can't be saved yet: an app may remember the person from before the clock went back. What's
            // read from here on refuses them too. Only the first time, or one such session would keep emptying the caches.
            db.AccessChanged();
        }

        if (db.Database.CurrentTransaction is not null)
        {
            return;
        }

        var timeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(SessionTouches.WriteTimeout);
        try
        {
            foreach (var ids in ahead.Select(session => session.Id).Chunk(500))
            {
                await db.Sessions.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
            }

            db.AccessChanged();
            foreach (var session in ahead)
            {
                _refused.TryRemove(session, out _);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // It's remembered, and the next read or the clean-up (SessionTouches) saves it.
        }
        finally
        {
            db.Database.SetCommandTimeout(timeout);
        }
    }

    internal sealed record ActiveSession(int UserId, string Username, int GroupId, DateTime LastSeen, DateTime Expires);

    /// <summary>What <see cref="ReadAsync"/> found: at most one of the two is set.</summary>
    internal readonly record struct SessionSnapshot(ActiveSession? Active, ActiveSession? Locked);

    internal static ClaimsPrincipal CreatePrincipal(int userId, string username, int groupId, string sessionId) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, username),
                new Claim(HomePortClaims.UserId, userId.ToString(CultureInfo.InvariantCulture)),
                new Claim(HomePortClaims.GroupId, groupId.ToString(CultureInfo.InvariantCulture)),
                new Claim(HomePortClaims.SessionId, sessionId),
            ],
            AuthSetup.Scheme));
}
