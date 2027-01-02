using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Auth;

/// <summary>Changes to <see cref="StepUpSettings"/>: an Admin on the Sign-in page; loosening them is itself confirmed.</summary>
internal static class StepUpAdmin
{
    public const string UpdateAction = "stepup.update";

    /// <summary>A change that asks for less than before, or changes what counts as a second step; raises a security alert.</summary>
    public const string WeakenAction = "stepup.weaken";

    public static async Task<AdminError?> SaveAsync(AdminCall call, StepUpSettings next, string? code, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Via.Kind != AdminVia.Ui || call.Caller is not { Id: not null, GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin changes this, on the Sign-in page.", Code: "stepup.forbidden");
        }

        if (next.Hours is < 1 or > StepUpSettings.MaxHours)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Ask again after 1 to {StepUpSettings.MaxHours} hours.", Code: "validation");
        }

        var current = await StepUp.SettingsAsync(call.Services, cancellationToken);
        if (!current.Damaged && current.Same(next))
        {
            return null;
        }

        // Asks whatever the settings say, also while nothing else does.
        // What can't be read may have asked for more.
        var weaker = current.Damaged || current.IsWeakenedBy(next);
        if (weaker && await SignInProof.RequireToWeakenAsync(call, code, cancellationToken) is { } refused)
        {
            return refused;
        }

        SettingsRepair.Audit(call.Db, call.Caller, call.Time, StepUpSettings.Section, current);
        await call.Services.GetRequiredService<SettingsStore>().SaveWholeAsync(StepUpSettings.Section, next.Copy(), cancellationToken);
        AdminAudit.Add(call, weaker ? WeakenAction : UpdateAction, Words(next));
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static string Words(StepUpSettings settings)
    {
        var others = Enum.GetValues<ConfirmGroup>().Where(group => settings.Chosen(group) != ConfirmedChanges.DefaultFor(group))
            .Select(group => $"; {ConfirmedChanges.Find(group).Title}: {ConfirmedChanges.Words(settings.Chosen(group))}");
        return $"Confirm it's you: {(settings.Ask ? HoursWords(settings) : "off")}; second step for what can do most: {OnOff(settings.Required)}; " +
               $"single sign-on's second step counts: {OnOff(settings.AcceptSso)}{string.Concat(others)}";
    }

    public static string HoursWords(StepUpSettings settings) =>
        settings.Window().TotalHours is 1 ? "every hour" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"every {settings.Window().TotalHours:0} hours");

    private static string OnOff(bool on) => on ? "on" : "off";
}
