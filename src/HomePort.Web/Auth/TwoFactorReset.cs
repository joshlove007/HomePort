using HomePort.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Lets an admin turn off someone's two-factor sign-in, for a lost phone or a TOTP secret that can no longer be
/// decrypted: <c>POST /admin/users/{id}/reset-2fa</c> (antiforgery token, Admin only). The person can then sign in with
/// their password and set it up again.
/// </summary>
internal static class TwoFactorReset
{
    public static string PathFor(int userId) => $"/admin/users/{userId.ToString(System.Globalization.CultureInfo.InvariantCulture)}/reset-2fa";

    public const string OwnNeedsCode = "Turn off your own two-factor sign-in under Account > Security, with a code or a recovery code. Without either, ask another Admin or use \"admin reset-2fa\" on the server.";

    /// <summary>Whether someone would turn off their own from their session: that takes a code, on the account page.</summary>
    public static bool IsOwn(CurrentUser caller, int userId) => caller.Id == userId && caller.SessionId is not null;

    public static void MapTwoFactorResetEndpoint(this IEndpointRouteBuilder app) =>
        app.MapPost("/admin/users/{id:int}/reset-2fa", async (int id, HttpContext http, IAntiforgery antiforgery, HomePortDb db, SecretStore secrets, TimeProvider time) =>
        {
            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.BadRequest();
            }

            if (IsOwn(CurrentUser.From(http), id))
            {
                return Results.Text(OwnNeedsCode, statusCode: StatusCodes.Status409Conflict);
            }

            return await ResetAsync(db, secrets, time, id, CurrentUser.From(http), http.RequestAborted) ? Results.NoContent() : Results.NotFound();
        }).RequireGroup(GroupLevels.Admin);

    /// <summary>Removes the user's TOTP secret, recovery codes and last used step, and records who did it. False when there's no such user, or it's the Local account, which always needs it.</summary>
    public static async Task<bool> ResetAsync(HomePortDb db, SecretStore secrets, TimeProvider time, int userId, CurrentUser admin, CancellationToken cancellationToken)
    {
        var stamp = User.NewSecurityStamp();
        var changed = await db.Users
            .Where(u => u.Id == userId && !u.IsLocalAccount)
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.TotpRecoveryCodes, (string?)null)
                .SetProperty(x => x.TotpLastStep, (long?)null)
                .SetProperty(x => x.SecurityStamp, stamp), cancellationToken);
        if (changed == 0)
        {
            return false;
        }

        await secrets.RemoveAsync(PasswordSignIn.TotpSecretName(userId), cancellationToken);
        db.AuditLog.Add(new AuditEntry
        {
            Time = time.GetUtcNow().UtcDateTime,
            UserId = admin.Id,
            Username = admin.Username,
            Action = "user.2fa.reset",
            Detail = $"two-factor sign-in turned off for user {userId.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
