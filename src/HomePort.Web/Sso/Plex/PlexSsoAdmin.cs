using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Sso.Plex;

/// <summary>
/// The Plex single sign-on admin page's change. Turning it on puts people's Plex tokens in a script-readable cookie
/// (on every app under <c>CookieDomain</c> when that is set), so only Admins switch it; Co-Admins can look.
/// </summary>
internal static class PlexSsoAdmin
{
    public static readonly AdminError AdminOnly = new(StatusCodes.Status403Forbidden, "Only Admins can turn Plex single sign-on on or off.");

    /// <summary>
    /// Saves the switch. Runs inside <c>AdminPage.ChangeAsync</c>: <paramref name="caller"/> was just re-read from the
    /// database in the same write transaction.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(HomePortDb db, CurrentUser caller, bool enabled, TimeProvider time, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminOnly;
        }

        var store = new SettingsStore(db, time);
        var settings = await store.GetToRepairAsync<PlexSsoSettings>(PlexSsoSettings.Section, cancellationToken);
        if (!settings.Damaged && settings.Enabled == enabled)
        {
            return null;
        }

        settings.Enabled = enabled;
        SettingsRepair.Audit(db, caller, time, PlexSsoSettings.Section, settings);
        AdminAudit.Add(db, caller, time, "sso.plex.update", enabled ? "Plex single sign-on on" : "Plex single sign-on off");
        await store.SaveWholeAsync(PlexSsoSettings.Section, settings, cancellationToken);
        return null;
    }

    /// <summary>How many accounts have a Plex token linked.</summary>
    public static Task<int> LinkedCountAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Secrets.CountAsync(s => s.Name.StartsWith("users.") && s.Name.EndsWith(".plexToken"), cancellationToken);
}
