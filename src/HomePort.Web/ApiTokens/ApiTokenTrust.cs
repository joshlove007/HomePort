using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// "Apply without approval": an Admin, confirming it's them (<see cref="FreshCode"/>), lets Rigging's service token change Rigging's own
/// tabs, categories and gated apps directly, High-risk changes included, so wiring an app takes one click. Off by
/// default. It adds no scope (<c>gate:write</c> is still needed for gate apps), and what reaches past Rigging's own items
/// still waits for approval: the gate-wide settings, and apps that get HomePort's cookie or use a local backend.
/// See docs/admin-api.md#apply-without-approval.
/// </summary>
internal static class ApiTokenTrust
{
    public const string OnAction = "apitoken.trust-on";
    public const string OffAction = "apitoken.trust-off";

    /// <summary>Recorded with each change made this way, next to the change's own entry.</summary>
    public const string AppliedAction = "apitoken.trusted-apply";

    /// <summary>Whether a token may be given this: Rigging's service token, already able to propose or make changes.</summary>
    public static bool Eligible(string kind, string? ownerScope, IEnumerable<string> scopes) =>
        kind == ApiToken.KindService && ItemOwners.Parse(ownerScope) == ItemOwner.Rigging &&
        scopes.Any(scope => scope is AgentScopes.ConfigPlan or AgentScopes.ConfigApply);

    /// <summary>
    /// Under a write transaction: a call relying on "apply without approval" must still have it, so turning it off (or
    /// revoking the token) also stops requests already in flight.
    /// </summary>
    public static async Task<AdminError?> CheckStillOnAsync(AdminCall call, CancellationToken cancellationToken)
    {
        if (call.Trust is null)
        {
            return null;
        }

        var (id, now) = (call.Via.TokenId, call.Now);
        return await call.Db.ApiTokens.AnyAsync(t => t.Id == id && t.TrustedSince != null && t.Revoked == null && t.Expires > now &&
                t.User!.GroupId == GroupLevels.Admin && !t.User.Locked && !t.User.Disabled, cancellationToken)
            ? null
            : new AdminError(StatusCodes.Status403Forbidden, "\"Apply without approval\" was turned off for this token; make a plan instead.", Code: "auth.high-risk");
    }

    /// <summary>Turns it on (the token's own Admin, on the API tokens page, confirmed) or off (any Admin).</summary>
    public static async Task<AdminError?> SetAsync(AdminCall call, int id, bool on, string? code, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Via.Kind != AdminVia.Ui || call.Caller is not { Id: { } callerId, GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin changes this, on the API tokens page.", Code: "token.trust-forbidden");
        }

        var row = await call.Db.ApiTokens.Include(t => t.User).FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (row is null)
        {
            return new AdminError(StatusCodes.Status404NotFound, "There's no token with that id.", Code: "token.not-found");
        }

        if (on == (row.TrustedSince is not null))
        {
            return null;
        }

        if (on)
        {
            if (row.Revoked is not null || row.Expires <= call.Now)
            {
                return new AdminError(StatusCodes.Status409Conflict, "That token has ended. Make a new one.", Code: "token.ended");
            }

            if (!Eligible(row.Kind, row.OwnerScope, ApiTokenScopes.Parse(row.Scopes)))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity,
                    "Only Rigging's service token with config:plan or config:apply can apply without approval.", Code: "token.trust-ineligible");
            }

            if (row.NeverExpires)
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity,
                    "A token that never expires can't apply without approval. Give it an end date first.", Code: "token.trust-never-expires");
            }

            if (row.UserId != callerId)
            {
                return new AdminError(StatusCodes.Status403Forbidden, $"Only {row.User!.Username}, who it acts for, can turn this on.", Code: "token.trust-owner");
            }

            var refused = await FreshCode.CheckAsync(call, row.User!, code, "api-trust-code", cancellationToken) switch
            {
                FreshCodeResult.Ok => null,
                FreshCodeResult.Limited => new AdminError(StatusCodes.Status429TooManyRequests, "Too many wrong codes. Wait a few minutes and try again.", Code: "token.trust-code-limit"),
                FreshCodeResult.Wrong => new AdminError(StatusCodes.Status422UnprocessableEntity, "That code didn't work. Use the current code from your authenticator app.", Code: "token.trust-code"),
                _ => new AdminError(StatusCodes.Status409Conflict, FreshCode.NothingToConfirmWith, Code: "token.trust-needs-2fa"),
            };
            if (refused is not null)
            {
                return refused;
            }
        }

        row.TrustedSince = on ? call.Now : null;
        AdminAudit.Add(call, on ? OnAction : OffAction, AdminAudit.Describe("API token", row.Id, row.Name));
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }
}

/// <summary>
/// Set on the <see cref="AdminCall"/> of a trusted token on a route that changes its own items. <see cref="AdminAudit"/>
/// records <see cref="ApiTokenTrust.AppliedAction"/> with the first change, which raises a security alert.
/// </summary>
internal sealed class TrustedUse
{
    public bool Recorded { get; set; }
}
