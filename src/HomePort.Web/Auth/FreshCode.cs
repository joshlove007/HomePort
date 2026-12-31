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

        return await CheckCodeAsync(call, user, code, purpose, cancellationToken);
    }

    /// <summary>Only the code: single sign-on doesn't count for it, and it's checked also when an Admin turned asking off.</summary>
    public static async Task<FreshCodeResult> CheckCodeAsync(AdminCall call, User user, string? code, string purpose, CancellationToken cancellationToken)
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

    /// <summary>
    /// <see cref="CheckAsync"/> for the signed-in person confirming their own action, as the refusal to show (null when it
    /// passes). <paramref name="purpose"/> names the wrong-code limit.
    /// </summary>
    public static async Task<AdminError?> RequireAsync(AdminCall call, string? code, string purpose, CancellationToken cancellationToken)
    {
        if (call.Caller.Id is not { } callerId || await call.Db.Users.FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken) is not { } user)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Your session has ended. Reload the page.", Code: "stepup.forbidden");
        }

        return await CheckAsync(call, user, code, purpose, cancellationToken) switch
        {
            FreshCodeResult.Ok => null,
            FreshCodeResult.Limited => new AdminError(StatusCodes.Status429TooManyRequests, "Too many wrong codes. Wait a few minutes and try again.", Code: "stepup.code-limit"),
            FreshCodeResult.Wrong => new AdminError(StatusCodes.Status422UnprocessableEntity, "That code didn't work. Use the current code from your authenticator app.", Code: "stepup.code"),
            _ => new AdminError(StatusCodes.Status409Conflict, NothingToConfirmWith, Code: "stepup.needs-2fa"),
        };
    }
}

/// <summary>
/// What someone typed to confirm a change that takes several saves (setting up SHIP saves its provider and the global
/// settings). The first save checks it with <see cref="FreshCode.RequireAsync"/>; once that passed the later ones do too,
/// since a code works only once and the first save itself stops single sign-on counting for this session. Someone with
/// nothing to confirm with yet (no HomePort code, no single sign-on that could count) isn't stopped: they couldn't get
/// one first without these very changes, and whoever holds their session could set up a code anyway. Each such change
/// is recorded and raises a security alert. Removing the last thing they could confirm with is itself confirmed
/// (<see cref="Oidc.OidcAdminActions.RemoveLinkAsync"/>), so a stolen session can't get here by taking it away.
/// </summary>
internal sealed class Confirmation(string? code)
{
    private bool _passed;

    public async Task<AdminError?> RequireAsync(AdminCall call, string purpose, CancellationToken cancellationToken)
    {
        if (_passed)
        {
            return null;
        }

        var status = await StepUp.StatusAsync(call.Services, call.Caller, cancellationToken);
        var refused = !status.HasCode && status.CanConfirm.Count == 0 && !call.IsToken
            ? null
            : await FreshCode.RequireAsync(call, code, purpose, cancellationToken);
        _passed = refused is null;
        return refused;
    }
}
