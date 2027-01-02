using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Admin;

/// <summary>The audit entry for a page that saved settings over stored ones that couldn't be read (<see cref="ReadableWhenDamaged"/>).</summary>
internal static class SettingsRepair
{
    public const string Action = "settings.repair";

    /// <summary>Adds it while <paramref name="before"/> couldn't be read; it's written with the save itself.</summary>
    public static void Audit(HomePortDb db, CurrentUser caller, TimeProvider time, string section, ReadableWhenDamaged before, string? note = null)
    {
        if (before.Damaged)
        {
            AdminAudit.Add(db, caller, time, Action, $"Saved '{section}' again, which couldn't be read{note}");
        }
    }
}
