using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>Changes to <see cref="StepUpSettings"/>: an Admin on the Sign-in page; loosening them is itself confirmed.</summary>
internal static class StepUpAdmin
{
    public const string UpdateAction = "stepup.update";

    /// <summary>A change that asks for less than before; raises a security alert.</summary>
    public const string WeakenAction = "stepup.weaken";

    public static async Task<AdminError?> SaveAsync(AdminCall call, StepUpSettings next, string? code, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Via.Kind != AdminVia.Ui || call.Caller is not { Id: { } callerId, GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin changes this, on the Sign-in page.", Code: "stepup.forbidden");
        }

        if (!StepUpSettings.Windows.Contains(next.SsoMinutes))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose how long single sign-on counts from the list.", Code: "validation");
        }

        var current = await StepUp.SettingsAsync(call.Services, cancellationToken);
        if (current.Required == next.Required && current.AcceptSso == next.AcceptSso && current.SsoMinutes == next.SsoMinutes)
        {
            return null;
        }

        var weaker = current.IsWeakenedBy(next);
        if (weaker)
        {
            var user = await call.Db.Users.FirstAsync(u => u.Id == callerId, cancellationToken);
            var refused = await FreshCode.CheckAsync(call, user, code, "confirm-settings-code", cancellationToken) switch
            {
                FreshCodeResult.Ok => null,
                FreshCodeResult.Limited => new AdminError(StatusCodes.Status429TooManyRequests, "Too many wrong codes. Wait a few minutes and try again.", Code: "stepup.code-limit"),
                FreshCodeResult.Wrong => new AdminError(StatusCodes.Status422UnprocessableEntity, "That code didn't work. Use the current code from your authenticator app.", Code: "stepup.code"),
                _ => new AdminError(StatusCodes.Status409Conflict, FreshCode.NothingToConfirmWith, Code: "stepup.needs-2fa"),
            };
            if (refused is not null)
            {
                return refused;
            }
        }

        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, next, cancellationToken);
        AdminAudit.Add(call, weaker ? WeakenAction : UpdateAction,
            $"Ask for a second factor: {OnOff(next.Required)}; single sign-on counts: {OnOff(next.AcceptSso)}; for: {WindowWords(next.SsoMinutes)}");
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public static string WindowWords(int minutes) => minutes switch
    {
        StepUpSettings.WholeSession => "the whole session",
        15 => "15 minutes",
        720 => "12 hours",
        _ => "1 hour",
    };

    private static string OnOff(bool on) => on ? "on" : "off";
}
