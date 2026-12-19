using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.HealthChecks;

/// <summary>
/// What the Health checks settings page saves. Where requests and pings go (the ping server, the services' addresses
/// and check ids) and who may start a run are an admin's (as in the config API); a co-admin's save keeps the stored
/// ones and changes only the switches and the schedule.
/// </summary>
internal static class HealthChecksPluginAdmin
{
    public const string AdminOnly = "Only admins can change the ping server, the services and who can run the checks.";

    public static async Task<AdminError?> SaveAsync(
        IServiceProvider services, CurrentUser caller, HealthChecksPluginSettings submitted, IReadOnlyList<HealthCheckItem> items, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var admin = caller.GroupId == GroupLevels.Admin;
        var next = Effective(submitted, items, await HealthChecksPluginSettings.ReadAsync(store, cancellationToken), caller);
        if (admin && items.Count > HealthCheckItem.MaxItems)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Check at most {HealthCheckItem.MaxItems} services");
        }

        if (admin && items.Select(item => item.Problem()).FirstOrDefault(problem => problem is not null) is { } problem)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
        }

        if (admin && !PluginNetwork.IsUsableUrl(next.PingUrl, out _))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The ping server must be an http:// or https:// address without a user name or password");
        }

        if (next.CronEnabled && !CronPlan.IsValid(next.CronSchedule))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The schedule isn't a cron expression HomePort understands");
        }

        if (next.RunGroupId == GroupLevels.Guest || !await db.Groups.AnyAsync(g => g.Id == next.RunGroupId, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose an existing group for who can run the checks");
        }

        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "healthchecks.settings", admin
            ? string.Create(CultureInfo.InvariantCulture, $"HealthChecks: enabled, pingUrl, 401/403, runGroupId, cron; {items.Count} service(s)")
            : "HealthChecks: enabled, 401/403, cron");
        await store.SaveAsync(HealthChecksPluginSettings.Section, next, cancellationToken);
        return null;
    }

    /// <summary><paramref name="submitted"/> and <paramref name="items"/>, with the stored targets and run group unless the caller is an admin.</summary>
    internal static HealthChecksPluginSettings Effective(
        HealthChecksPluginSettings submitted, IReadOnlyList<HealthCheckItem> items, HealthChecksPluginSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return new HealthChecksPluginSettings
        {
            Enabled = submitted.Enabled,
            PingUrl = admin ? submitted.PingUrl.Trim() : stored.PingUrl,
            Items = admin ? HealthCheckItem.Serialize(items) : stored.Items,
            UnauthorizedIsUp = submitted.UnauthorizedIsUp,
            ForbiddenIsUp = submitted.ForbiddenIsUp,
            RunGroupId = admin ? submitted.RunGroupId : stored.RunGroupId,
            CronEnabled = submitted.CronEnabled,
            CronSchedule = submitted.CronSchedule.Trim(),
        };
    }
}
