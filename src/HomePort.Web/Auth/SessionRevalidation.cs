using System.Security.Claims;
using HomePort.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace HomePort.Web.Auth;

/// <summary>
/// Interactive (admin) pages keep one connection open, so the per-request cookie check doesn't run while they're
/// used. This re-checks the session every minute; a revoked session or changed group signs the page out.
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
        var active = await Sessions.FindActiveAsync(db, user.SessionId, time.GetUtcNow().UtcDateTime, cancellationToken);
        return active is not null && active.GroupId == user.GroupId;
    }
}
