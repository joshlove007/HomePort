using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>What <see cref="FreshCode.CheckAsync"/> found.</summary>
internal enum FreshCodeResult
{
    Ok,

    /// <summary>Too many wrong codes lately; wait.</summary>
    Limited,

    /// <summary>The account has no two-factor sign-in to ask a code of.</summary>
    NoTwoFactor,

    Wrong,
}

/// <summary>
/// A person confirming something risky with the current code from their authenticator app, whatever their session's age:
/// making an <c>admin:high</c> token, approving a High-risk plan. A code works once (it's used up here, as at sign-in),
/// and wrong codes are limited per account and purpose.
/// </summary>
internal static class FreshCode
{
    public const int Attempts = 5;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <param name="purpose">Names the wrong-code limit (<c>admin-high-code</c>, <c>plan-approve-code</c>).</param>
    public static async Task<FreshCodeResult> CheckAsync(AdminCall call, User user, string? code, string purpose, CancellationToken cancellationToken)
    {
        var limits = call.Services.GetRequiredService<RequestLimits>();
        var key = purpose + ":" + user.Id.ToString(CultureInfo.InvariantCulture);
        if (limits.IsLimited(key, Attempts, Window))
        {
            return FreshCodeResult.Limited;
        }

        var secret = await call.Services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(user.Id), cancellationToken);
        if (!Totp.IsUsableSecret(secret))
        {
            return FreshCodeResult.NoTwoFactor;
        }

        // Only a newer step than the last one used counts, and claiming it is one conditional update, so a code works once.
        if (Totp.Match(secret!, code, call.Time.GetUtcNow(), user.TotpLastStep) is not { } step ||
            await call.Db.Users
                .Where(u => u.Id == user.Id && (u.TotpLastStep == null || u.TotpLastStep < step))
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpLastStep, step), cancellationToken) != 1)
        {
            limits.Hit(key);
            return FreshCodeResult.Wrong;
        }

        user.TotpLastStep = step;
        return FreshCodeResult.Ok;
    }
}
