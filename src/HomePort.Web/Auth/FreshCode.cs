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

    /// <summary>Nothing to confirm with: no HomePort code, and no single sign-on that counts.</summary>
    NoTwoFactor,

    Wrong,
}

/// <summary>
/// A person confirming something risky: making an <c>admin:high</c> token, approving a High-risk plan, letting a token
/// apply without approval. The one server-side gate for all of them (<see cref="StepUpSettings"/>): a single sign-on
/// second step that counts (<see cref="StepUp"/>), else the current code from their authenticator app, whatever their
/// session's age; nothing when an Admin turned asking off. A code works once (it's used up here, as at sign-in), and
/// wrong codes are limited per account and purpose.
/// </summary>
internal static class FreshCode
{
    public const int Attempts = 5;

    public const string NothingToConfirmWith =
        "Confirm it's you first: turn on two-factor sign-in (Account > Security) for a code, or confirm with your single sign-on.";

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <param name="purpose">Names the wrong-code limit (<c>admin-high-code</c>, <c>plan-approve-code</c>).</param>
    public static async Task<FreshCodeResult> CheckAsync(AdminCall call, User user, string? code, string purpose, CancellationToken cancellationToken)
    {
        // These confirm a person; a token never does.
        if (call.IsToken)
        {
            return FreshCodeResult.NoTwoFactor;
        }

        var settings = await StepUp.SettingsAsync(call.Services, cancellationToken);
        if (!settings.Required ||
            (call.Via.Kind == AdminVia.Ui && call.Caller.Id == user.Id &&
             (await StepUp.SsoAsync(call.Services, user.Id, call.Caller.SessionId, settings, cancellationToken)).Counting is not null))
        {
            return FreshCodeResult.Ok;
        }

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

        // Nothing typed isn't a guess (a page sends none while it thinks single sign-on counts).
        if (string.IsNullOrWhiteSpace(code))
        {
            return FreshCodeResult.Wrong;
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
