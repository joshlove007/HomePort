using System.Security.Claims;
using HomePort.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace HomePort.Web.Auth;

/// <summary>
/// Interactive (admin) pages keep one connection open, so the per-request cookie check doesn't run while they're
/// used. This re-checks the session every minute; a revoked session or changed group signs the page out, and an open
/// page keeps the session's "last seen" current.
/// </summary>
internal sealed class SessionRevalidation(ILoggerFactory loggerFactory, IServiceScopeFactory scopes, TimeProvider time)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken) =>
        IsStillValidAsync(authenticationState.User, cancellationToken);

    internal async Task<bool> IsStillValidAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var user = CurrentUser.From(principal);
        if (user.SessionId is null)
        {
            return false;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = time.GetUtcNow().UtcDateTime;
        if (await FindAsOpenedAsync(db, user, now, cancellationToken) is not { } active)
        {
            return false;
        }

        Sessions.Touch(scope.ServiceProvider, user.SessionId, active, now);
        return true;
    }

    /// <summary>
    /// The session behind a page that <paramref name="opened"/> has open, or null when it ended or the person's group isn't
    /// the one the page was opened with: what the page shows and offers was made for that one.
    /// </summary>
    internal static async Task<Sessions.ActiveSession?> FindAsOpenedAsync(HomePortDb db, CurrentUser opened, DateTime now, CancellationToken cancellationToken) =>
        opened.SessionId is { } sessionId && await Sessions.FindActiveAsync(db, sessionId, now, cancellationToken) is { } active &&
        active.UserId == opened.Id && active.GroupId == opened.GroupId ? active : null;
}
