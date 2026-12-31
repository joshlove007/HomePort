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

    /// <summary>The right code, but it was used already. Not a guess, so it doesn't count towards the limit.</summary>
    Used,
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

    public const string UsedMessage = "That code was used already. Wait for the next one in your authenticator app.";

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <param name="purpose">Names the wrong-code limit (<c>admin-high-code</c>, <c>plan-approve-code</c>).</param>
    /// <param name="atMost">How old a single sign-on may be at most, whatever the setting says.</param>
    public static async Task<FreshCodeResult> CheckAsync(AdminCall call, User user, string? code, string purpose, CancellationToken cancellationToken, TimeSpan? atMost = null)
    {
        // These confirm a person; a token never does.
        if (call.IsToken)
        {
            return FreshCodeResult.NoTwoFactor;
        }

        var settings = await StepUp.SettingsAsync(call.Services, cancellationToken);
        if (!settings.Required ||
            (call.Via.Kind == AdminVia.Ui && call.Caller.Id == user.Id &&
             (await StepUp.SsoAsync(call.Services, user.Id, call.Caller.SessionId, settings, cancellationToken, atMost)).Counting is not null))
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
        var now = call.Time.GetUtcNow();
        if (Totp.Match(secret!, code, now, user.TotpLastStep) is not { } step)
        {
            if (user.TotpLastStep is { } last && Totp.Match(secret!, code, now, last - 1) == last)
            {
                return FreshCodeResult.Used;
            }

            limits.Hit(key);
            return FreshCodeResult.Wrong;
        }

        if (await call.Db.Users
                .Where(u => u.Id == user.Id && (u.TotpLastStep == null || u.TotpLastStep < step))
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpLastStep, step), cancellationToken) != 1)
        {
            return FreshCodeResult.Used;
        }

        user.TotpLastStep = step;
        return FreshCodeResult.Ok;
    }

    /// <summary>The refusal to show, or null when it passed.</summary>
    internal static AdminError? Refusal(FreshCodeResult result) =>
        result switch
        {
            FreshCodeResult.Ok => null,
            FreshCodeResult.Limited => new AdminError(StatusCodes.Status429TooManyRequests, "Too many wrong codes. Wait a few minutes and try again.", Code: "stepup.code-limit"),
            FreshCodeResult.Wrong => new AdminError(StatusCodes.Status422UnprocessableEntity, "That code didn't work. Use the current code from your authenticator app.", Code: "stepup.code"),
            FreshCodeResult.Used => new AdminError(StatusCodes.Status422UnprocessableEntity, UsedMessage, Code: "stepup.code"),
            _ => new AdminError(StatusCodes.Status409Conflict, NothingToConfirmWith, Code: "stepup.needs-2fa"),
        };
}

/// <summary>
/// What someone typed to confirm a change to the sign-in settings (<see cref="Oidc.SignInProof.RequireForSettingsAsync"/>).
/// Some take several saves (setting up SHIP saves its provider and the global settings): once the first passed the later ones
/// do too, since a code works only once and the first save itself stops single sign-on counting for this session.
/// </summary>
internal sealed class Confirmation(string? code)
{
    private bool _passed;
    private Func<AdminCall, CancellationToken, Task<AdminError?>>? _instead;

    /// <summary>
    /// Checked before the write transaction (<see cref="Oidc.SignInProof.ForApiAsync"/>): the stamp must still hold, or
    /// <paramref name="error"/> is the refusal.
    /// </summary>
    public static Confirmation Checked(string? stamp, AdminError? error) => new(null)
    {
        _instead = async (call, cancellationToken) => error ?? await Oidc.SignInProof.StillAsync(call.Db, call.Caller, stamp, cancellationToken),
    };

    /// <summary>For a plan's steps: nobody is asked now, and <paramref name="note"/> says that approving the plan has to.</summary>
    public static Confirmation Noting(Action note) => new(null)
    {
        _instead = (_, _) =>
        {
            note();
            return Task.FromResult<AdminError?>(null);
        },
    };

    public async Task<AdminError?> RequireAsync(AdminCall call, string purpose, CancellationToken cancellationToken)
    {
        if (_passed)
        {
            return null;
        }

        if (_instead is not null)
        {
            return await _instead(call, cancellationToken);
        }

        var refused = await Oidc.SignInProof.RequireForSettingsAsync(call, code, purpose, cancellationToken);
        _passed = refused is null;
        return refused;
    }
}
