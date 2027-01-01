using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Plex;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's lock screen routes (docs/spec/api/index.md, users; docs/spec/auth-and-sso.md §3 "Lock screen"):
/// <c>POST /users/lock</c> locks the caller's current session and <c>POST /users/unlock</c> unlocks it with the
/// account's password. HomePort locks the session rather than the account (<see cref="User.Locked"/> is an admin's
/// block), and a locked session is refused everywhere, forward auth included (<see cref="ScreenLock"/>).
/// </summary>
internal static class LockCompatEndpoints
{
    public const string LockAction = "user.screen-lock";
    public const string UnlockAction = "user.screen-unlock";

    public static RouteGroupBuilder MapLockCompat(this RouteGroupBuilder api)
    {
        // Organizr has no form key on these; HomePort checks the origin anyway, as on its other POST routes.
        api.MapPost("/users/lock", LockAsync).RequireCompatGroup(GroupLevels.AnySignedIn).RequireCompatFormKey();
        // No level check: a locked session is a guest until this unlocks it.
        api.MapPost("/users/unlock", UnlockAsync).RequireCompatFormKey();
        return api;
    }

    private static async Task<IResult> LockAsync(HttpContext http, HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        var caller = CompatCaller.From(http);
        if (caller is not { Id: { } userId, SessionId: { } sessionId })
        {
            // The API key alone has no session to lock.
            return OrganizrResponse.Error("There is no session to lock", StatusCodes.Status422UnprocessableEntity);
        }

        if (!await ScreenLock.SetAsync(db, sessionId, userId, locked: true, time.GetUtcNow().UtcDateTime, cancellationToken))
        {
            return OrganizrResponse.NotAuthorized();
        }

        AdminAudit.Add(db, caller, time, LockAction, $"ip={PasswordSignIn.ClientIp(http)}");
        await db.SaveChangesAsync(cancellationToken);

        // The middleware that deletes app SSO cookies of signed-out browsers ran before this request was locked, so delete
        // them here (Jellyfin, its gate hand-off, Seerr, Plex). The HomePort and compat cookies stay for the unlock.
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        await SsoSignIn.SigningOutAsync(http, user, cancellationToken);
        await PlexSso.ClearCookieAsync(http, user, cancellationToken);
        return OrganizrResponse.Success(message: "User locked");
    }

    private static async Task<IResult> UnlockAsync(
        HttpContext http, HomePortDb db, PasswordSignIn signIn, SignInHooks hooks, SignInThrottle throttle, SettingsStore settings, ShipActivity activity, TimeProvider time, CancellationToken cancellationToken)
    {
        if (ScreenLock.LockedSessionId(http) is not { } sessionId)
        {
            // Signed in normally there's nothing to unlock; anyone else has no session to unlock.
            return CurrentUser.From(http).IsSignedIn
                ? OrganizrResponse.Success(message: "User was not locked")
                : OrganizrResponse.NotAuthorized();
        }

        var user = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.User).FirstOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return OrganizrResponse.NotAuthorized();
        }

        var body = await CompatRequest.ReadAsync(http, cancellationToken);
        if (string.IsNullOrEmpty(body.GetValueOrDefault("password")))
        {
            return OrganizrResponse.Error("Password was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (await PasswordChange.OfferAsync(db, user, ldap, cancellationToken) == PasswordChangeOffer.NoPassword || await ShipMode.FollowsAsync(db, user, cancellationToken))
        {
            return OrganizrResponse.Error("This account has no password. Sign in again instead.", StatusCodes.Status409Conflict);
        }

        // The sign-in's own check: the same backends, lockout (per account and address) and audit of failures.
        var signinSettings = await signIn.GetSettingsAsync(cancellationToken);
        var check = await signIn.CheckPasswordAsync(http, signinSettings, user.Username, body["password"], cancellationToken, signedInAs: user.Id);
        if (check.Status == SignInStatus.LockedOut)
        {
            return OrganizrResponse.Error("User is locked out", StatusCodes.Status403Forbidden);
        }

        if (check is not { Status: SignInStatus.Success, User.Id: var checkedId } || checkedId != user.Id)
        {
            return OrganizrResponse.Error("User credentials incorrect", StatusCodes.Status401Unauthorized);
        }

        // Read now, not before the password check: a directory bind can take a while, and the session may expire meanwhile.
        // The stamp the password was checked under must still hold, as for a sign-in (PasswordSignIn.CompleteAsync), and
        // an imported Organizr token's account must still be in the group the token was issued for (else it's revoked).
        if (!await activity.UnlockAsync(sessionId, () => ScreenLock.SetAsync(db, sessionId, user.Id, locked: false, time.GetUtcNow().UtcDateTime, cancellationToken,
                check.Stamp ?? check.User!.SecurityStamp, ScreenLock.LockedIssuedGroupId(http))))
        {
            return OrganizrResponse.NotAuthorized();
        }

        throttle.RecordSuccess(SignInThrottle.AccountKey(user.Id));
        AdminAudit.Add(db, new CurrentUser(user.Id, user.Username, user.GroupId, sessionId), time, UnlockAction, $"ip={PasswordSignIn.ClientIp(http)}");
        await db.SaveChangesAsync(cancellationToken);

        // While locked the browser counted as signed out, so the compat cookie and the app SSO cookies (Jellyfin, Seerr,
        // Plex) were cleared as stale. The signed-in hooks set them again, as after a fresh password sign-in.
        http.User = Sessions.CreatePrincipal(user.Id, user.Username, user.GroupId, sessionId);
        // The Local account's password is for HomePort alone, so other apps never get it.
        await hooks.RunSignedInAsync(
            new SignInEvent(http, check.User!, check.Method ?? PasswordSignIn.LocalMethod, user.IsLocalAccount ? null : body["password"], new Dictionary<string, string>()), cancellationToken);
        return OrganizrResponse.Success(message: "User unlocked");
    }
}
