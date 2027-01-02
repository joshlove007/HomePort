using HomePort.Web.Admin;
using HomePort.Web.AdminApi;

namespace HomePort.Web.Auth;

/// <summary>What every change to how people sign in goes through, on the admin pages and in the admin API alike.</summary>
internal static class SignInChanges
{
    /// <summary>
    /// Audit action: a token changed how people sign in. It names the token and the fields, with how far a number went when it got
    /// weaker and no other value, and raises a security alert.
    /// </summary>
    public const string ByTokenAction = "signin.by-token";

    /// <summary>A person confirms it's them (<see cref="Confirmation"/>); a token needs <see cref="AgentScopes.AdminHigh"/> instead.</summary>
    /// <param name="given">What the page's form took; the admin API's is on the call (<see cref="AdminCall.Confirmation"/>).</param>
    public static async Task<AdminError?> ConfirmAsync(AdminCall call, Confirmation? given, string purpose, CancellationToken cancellationToken) =>
        call.IsToken
            ? call.HighRisk("Changing how people sign in", "This change to how people sign in is High risk: it needs a token with admin:high, or a person.")
            : await (call.Confirmation ?? given ?? new Confirmation(null)).RequireAsync(call, ConfirmGroup.SignIn, purpose, cancellationToken);

    /// <summary>
    /// A token changes these settings only while its Admin has a second step, as when they gave it the right to. That they're
    /// still an active Admin is checked with every request already (<see cref="ApiTokens.ApiTokenAuth"/>).
    /// </summary>
    /// <param name="what">What the token wants to change, as the refusal says it.</param>
    public static async Task<AdminError?> CheckOwnerAsync(AdminCall call, CancellationToken cancellationToken, string what = "how people sign in") =>
        !call.IsToken ? null : (call.Caller.Id is { } owner ? await StepUp.SecondStepAsync(call.Services, owner, cancellationToken) : SecondStep.None) switch
        {
            SecondStep.Has => null,
            SecondStep.NotNow when await StepUp.IsUnreadableAsync(call.Services, call.Caller.Id!.Value, cancellationToken) => Settings.SettingsApiEndpoints.Unreadable,
            SecondStep.NotNow => new AdminError(StatusCodes.Status503ServiceUnavailable,
                "HomePort can't check right now that this token's Admin has a second step: their single sign-on can't be reached. Nothing was changed. Try again later.",
                Code: "auth.owner-second-step-unknown"),
            _ => new AdminError(StatusCodes.Status403Forbidden,
                $"This token's Admin has no second step any more, so it can't change {what}. They set up two-factor sign-in under Account > Security.", Code: "auth.owner-second-step"),
        };

    /// <summary>Records what a token changed. <paramref name="fields"/> are the area and the API's own names for the settings,
    /// <paramref name="inUse"/> what says who somebody is at sign-in after the change (<see cref="Settings.TokenFields.Parts"/>).</summary>
    public static void AuditToken(AdminCall call, IEnumerable<Settings.WeakerField> fields, IReadOnlyList<string> inUse)
    {
        if (call.Via is { Kind: AdminVia.Api, TokenId: { } id })
        {
            AdminAudit.Add(call, ByTokenAction, AdminAudit.Describe("API token", id, call.Via.TokenName ?? string.Empty, fields.Select(field => field.Saved)) + Settings.WeakerField.SavedInUse(inUse));
        }
    }

    public static AdminError PersonOnly(string what) => new(StatusCodes.Status403Forbidden, what + " A token can't, with admin:high or without.", Code: "auth.not-for-tokens");
}
