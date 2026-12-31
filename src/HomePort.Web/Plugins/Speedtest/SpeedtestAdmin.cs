using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Speedtest;

/// <summary>What the Speed test settings page and <c>PATCH /settings/speedtest</c> save.</summary>
internal static class SpeedtestAdmin
{
    public static async Task<AdminError?> SaveAsync(AdminCall call, SpeedtestSettings settings, CancellationToken cancellationToken)
    {
        if (!await call.Db.Groups.AnyAsync(g => g.Id == settings.MenuGroupId, cancellationToken))
        {
            return ApiBody.FieldError("menuGroupId", "Choose an existing group");
        }

        // Added first: SaveAsync below writes it together with the settings.
        AdminAudit.Add(call, "speedtest.settings", "Speed test: enabled, menuGroupId");
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(SpeedtestSettings.Section, settings, cancellationToken);
        return null;
    }
}
