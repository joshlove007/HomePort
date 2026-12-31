using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;

namespace HomePort.Web.Users.Avatars;

/// <summary>What the Profile pictures section and <c>PATCH /settings/profile-pictures</c> save. Admins only.</summary>
internal static class AvatarAdmin
{
    public static readonly AdminError OnlyAdmins = new(StatusCodes.Status403Forbidden, "Only admins can change profile picture settings.");

    public static async Task<AdminError?> SaveAsync(AdminCall call, AvatarSettings settings, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return OnlyAdmins;
        }

        if (!CronExpression.TryParse(settings.CronSchedule, out _))
        {
            return ApiBody.FieldError("cronSchedule", "The schedule isn't a valid cron expression (minute hour day month weekday).");
        }

        settings.CronSchedule = string.Join(' ', settings.CronSchedule.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var store = call.Services.GetRequiredService<SettingsStore>();
        var stored = await store.GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
        settings.Other = stored.Other;
        AdminAudit.Add(call, "config.update", $"Profile pictures: {ChangedFields.Words(ChangedFields.Between(stored, settings))}");
        await store.SaveAsync(AvatarSettings.Section, settings, cancellationToken);
        return null;
    }
}
