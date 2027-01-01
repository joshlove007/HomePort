using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin;

/// <summary>
/// Whether the caller of the request that is running may still make its change: asked under the write lock by
/// <see cref="AdminWrite"/>, by the few changes with a transaction of their own, just before one that isn't in the database
/// (a file, another app), and once a body has arrived (<see cref="RequestBody"/>). A token must still work (as <see cref="ApiTokenAuth"/> checks it) with the scopes and owner
/// limit it came with, the Organizr API key must still be the install's (and a session sent along still active, because the
/// request acts as its person), and a person's session must still be active in a
/// group at least as high. Null outside a request (the command line, background work) and for somebody not signed in. A
/// page's own connection asks for itself (<c>AdminPage.ResolveCallerAsync</c>).
/// </summary>
internal static class SaveCheck
{
    /// <summary>The refusal in words, for HomePort's own pages.</summary>
    public const string PageMessage = "You're signed out or your group changed, so nothing was changed. Reload the page.";

    private const string RefusedItem = "homeport:refused-at-save";

    /// <summary>The refusal for the request running on this flow; null when its change may go on.</summary>
    public static async Task<AdminError?> RefusalAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        // The accessor reads the current request from the flow itself, and finds none once that request is over.
        if (new HttpContextAccessor().HttpContext is not { } http || await RefusalAsync(http, db, cancellationToken) is not { } refusal)
        {
            return null;
        }

        http.Items[RefusedItem] = true;
        return refusal;
    }

    /// <summary>
    /// Whether this request's change was refused here. An idempotency key doesn't keep that answer: the same request may be
    /// fine once the person has signed in again.
    /// </summary>
    public static bool Refused(HttpContext http) => http.Items.ContainsKey(RefusedItem);

    public static async Task<AdminError?> RefusalAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        if (IsPageConnection(http))
        {
            return null;
        }

        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        if (AgentAuth.CallerFrom(http.User) is { TokenId: { } agentId } agent)
        {
            return await TokenRefusalAsync(http, db, agentId, agent.Scopes!, agent.OwnerScope, now, cancellationToken);
        }

        // On /api/v2 a token or the API key wins over a session that came along (CompatCaller).
        if (ApiTokenAuth.Covering(http) is { } token)
        {
            return await TokenRefusalAsync(http, db, token.Id, token.Scopes, ItemOwners.Parse(token.OwnerScope), now, cancellationToken) is null
                ? null
                : AdminError.NotAuthorized;
        }

        var person = CurrentUser.From(http);
        if (ApiTokenScopes.IsApiRequest(http) && CompatSession.IsApiKey(http))
        {
            // The key gives the level, a session that came along the person: their own account, and the name in the audit log.
            return await CompatSession.IsStillApiKeyAsync(http, cancellationToken) && (!person.IsSignedIn || await ActiveAsync(db, person, now, cancellationToken) is not null)
                ? null
                : AdminError.NotAuthorized;
        }

        if (!person.IsSignedIn)
        {
            return null;
        }

        var active = await ActiveAsync(db, person, now, cancellationToken);
        var onAdminApi = http.GetEndpoint()?.Metadata.GetMetadata<AdminApiAccess>() is not null;
        return active is null
            ? onAdminApi ? new AdminError(StatusCodes.Status401Unauthorized, "Your session has ended, so nothing was changed. Sign in again.", Code: "auth.required") : AdminError.NotAuthorized
            : !GroupLevels.Allows(active.GroupId, person.GroupId)
                ? onAdminApi ? new AdminError(StatusCodes.Status403Forbidden, "Your group changed, so nothing was changed. Try again.", Code: "auth.level") : AdminError.NotAuthorized
                : null;
    }

    /// <summary>A Blazor page's connection: it lasts longer than any answer, and each change there checks its own caller.</summary>
    internal static bool IsPageConnection(HttpContext http) => http.Request.Path.StartsWithSegments("/_blazor");

    /// <summary>The person's session, when it still works and is still theirs.</summary>
    private static async Task<Sessions.ActiveSession?> ActiveAsync(HomePortDb db, CurrentUser person, DateTime now, CancellationToken cancellationToken) =>
        person.SessionId is { } id && await Sessions.FindActiveAsync(db, id, now, cancellationToken) is { } active && active.UserId == person.Id ? active : null;

    private static async Task<AdminError?> TokenRefusalAsync(
        HttpContext http, HomePortDb db, int id, IEnumerable<string> scopes, ItemOwner? ownerScope, DateTime now, CancellationToken cancellationToken)
    {
        var row = await db.ApiTokens.AsNoTracking().Where(t => t.Id == id)
            .Select(t => new { t.Kind, t.Scopes, t.OwnerScope, t.TrustedSince, t.Expires, t.Revoked, t.AllowedNetworks, t.User!.GroupId, t.User.Locked, t.User.Disabled })
            .FirstOrDefaultAsync(cancellationToken);
        if (row?.Revoked is not null)
        {
            return new AdminError(StatusCodes.Status401Unauthorized, "The token was revoked, so nothing was changed.", Code: "auth.token-revoked");
        }

        if (row?.Expires <= now)
        {
            return new AdminError(StatusCodes.Status401Unauthorized, "The token has expired, so nothing was changed.", Code: "auth.token-expired");
        }

        if (row is null || ApiTokenAuth.OwnerRefusal(row.GroupId, row.Locked, row.Disabled) is not null ||
            ApiTokenAuth.SettingsRefusal(row.Kind, row.Scopes, row.AllowedNetworks, row.TrustedSince is not null, row.Expires, row.OwnerScope) is not null ||
            !ApiTokenAuth.AllowedFrom(row.AllowedNetworks, ClientAddress.Verified(http)))
        {
            return new AdminError(StatusCodes.Status401Unauthorized, "The token doesn't work any more, so nothing was changed.", Code: "auth.token-refused");
        }

        return scopes.Except(ApiTokenScopes.Parse(row.Scopes), StringComparer.Ordinal).Any() || ItemOwners.Parse(row.OwnerScope) != ownerScope
            ? new AdminError(StatusCodes.Status403Forbidden, "What the token may do changed, so nothing was changed. Send the request again.", Code: "auth.scope")
            : null;
    }
}
