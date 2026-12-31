using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>What <see cref="FreshCode.CheckCodeAsync"/> found.</summary>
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
/// Checks the current code from a person's authenticator app. A code works once (it's used up here, as at sign-in), and
/// wrong codes are limited per account and purpose. <see cref="Oidc.SignInProof"/> decides whether one is asked for.
/// </summary>
internal static class FreshCode
{
    public const int Attempts = 5;

    public const string NothingToConfirmWith =
        "Confirm it's you first: turn on two-factor sign-in (Account > Security) for a code, or confirm with your single sign-on.";

    public const string UsedMessage = "That code was used already. Wait for the next one in your authenticator app.";

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <param name="purpose">Names the wrong-code limit (<c>admin-high-code</c>, <c>plan-approve-code</c>).</param>
    public static async Task<FreshCodeResult> CheckCodeAsync(AdminCall call, User user, string? code, string purpose, CancellationToken cancellationToken)
    {
        var limits = call.Services.GetRequiredService<RequestLimits>();
        var key = LimitKey(purpose, user);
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
            if (Totp.WasUsed(secret!, code, now, user.TotpLastStep))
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

    public static string LimitKey(string purpose, User user) => purpose + ":" + user.Id.ToString(CultureInfo.InvariantCulture);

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
/// What someone gave to confirm a change to the settings (<see cref="Oidc.SignInProof.RequireAsync"/>). Some take several saves
/// (setting up SHIP saves its provider and the global settings), or belong to two groups (a tab and its address): once the
/// first passed, so does what asks no more than that, since a code works only once and the first save itself stops single
/// sign-on counting for this session.
/// </summary>
internal sealed class Confirmation(string? code)
{
    private ConfirmChoice? _covers;
    private ConfirmNeed _need;

    /// <summary>What it was refused for, when that's only because the person has to confirm it's them first.</summary>
    public ConfirmAsk? Asked { get; private set; }

    private Func<AdminCall, ConfirmGroup, CancellationToken, Task<AdminError?>>? _instead;

    /// <summary>
    /// Checked for each group in <paramref name="results"/> before the write transaction (<see cref="Oidc.SignInProof.ForApiAsync"/>): the
    /// stamp must still hold, or the error is the refusal.
    /// </summary>
    public static Confirmation Checked(IReadOnlyDictionary<ConfirmGroup, (string? Stamp, AdminError? Error)> results) => new(null)
    {
        _instead = async (call, group, cancellationToken) => !results.TryGetValue(group, out var result)
            ? throw new InvalidOperationException($"Confirmed for {string.Join(", ", results.Keys)}, but the change asks for {group}.")
            : result.Error ?? await Oidc.SignInProof.StillAsync(call.Db, call.Caller, result.Stamp, cancellationToken),
    };

    /// <summary>Nobody is asked now; <paramref name="note"/> hears what for. For a plan's steps, whose approval asks.</summary>
    public static Confirmation Noting(Action<ConfirmGroup> note) => new(null)
    {
        _instead = (_, group, _) =>
        {
            note(group);
            return Task.FromResult<AdminError?>(null);
        },
    };

    /// <summary>Answers with <paramref name="refusal"/> and tells <paramref name="note"/> what was asked, to learn whether a change asks.</summary>
    public static Confirmation Refusing(AdminError refusal, Action<ConfirmGroup> note) => new(null)
    {
        _instead = (_, group, _) =>
        {
            note(group);
            return Task.FromResult<AdminError?>(refusal);
        },
    };

    public async Task<AdminError?> RequireAsync(
        AdminCall call, ConfirmGroup group, string purpose, CancellationToken cancellationToken, ConfirmNeed need = ConfirmNeed.Any)
    {
        if (_instead is not null)
        {
            return await _instead(call, group, cancellationToken);
        }

        if (_covers is { } covers && (need == ConfirmNeed.Any || need == _need) &&
            (await StepUp.SettingsAsync(call.Services, cancellationToken)).ChoiceFor(group) <= covers)
        {
            return null;
        }

        (var refused, _covers) = await Oidc.SignInProof.PassAsync(call, group, code, purpose, need, cancellationToken, justNow: true);
        (_need, Asked) = (need, refused?.Ask);
        return refused;
    }
}
