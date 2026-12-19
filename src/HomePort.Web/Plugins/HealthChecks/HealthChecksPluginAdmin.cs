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
        var stored = await HealthChecksPluginSettings.ReadAsync(store, cancellationToken);
        var next = Effective(submitted, items, stored, caller);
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

        // Only a change is checked, so a stored value a co-admin can't fix never blocks their saves.
        if (next.RunGroupId != stored.RunGroupId && !PluginGroups.IsHealthCheckRunners(next.RunGroupId, await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose an existing group for who can run the checks");
        }

        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "healthchecks.settings", admin
            ? string.Create(CultureInfo.InvariantCulture, $"HealthChecks: enabled, pingUrl, 401/403, runGroupId, cron; {items.Count} service(s)")
            : "HealthChecks: enabled, 401/403, cron");
        await store.SaveAsync(HealthChecksPluginSettings.Section, next, cancellationToken);
        return null;
    }

    /// <summary>
    /// The page's form for <paramref name="stored"/>: a copy of the settings without the stored list (the services are
    /// edited as items, see <see cref="ItemsFor"/>), so editing the form never touches what was read.
    /// </summary>
    internal static (HealthChecksPluginSettings Settings, List<HealthCheckItem> Items) FormFor(HealthChecksPluginSettings stored, CurrentUser caller)
    {
        var items = ItemsFor(stored, caller);
        var settings = Components.Admin.FormSnapshot.Copy(stored);
        settings.Items = string.Empty;
        return (settings, items);
    }

    /// <summary>
    /// The services as the page shows them to <paramref name="caller"/>: below Admin the check ids are masked, since an id
    /// alone lets anyone send pings (and a co-admin's save keeps the stored ones anyway).
    /// </summary>
    internal static List<HealthCheckItem> ItemsFor(HealthChecksPluginSettings settings, CurrentUser caller)
    {
        var items = HealthCheckItem.Parse(settings.Items);
        if (caller.GroupId != GroupLevels.Admin)
        {
            items.ForEach(item => item.Uuid = SecretStore.Masked);
        }

        return items;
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
