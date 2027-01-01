using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.SelfService;

namespace HomePort.Web.Plugins.HealthChecks;

/// <summary>
/// Organizr's HealthChecks plugin routes (docs/spec/api/index.md, "plugin:healthChecks"): the settings form and
/// "run now", which answers each service's result (name, up, what was seen, whether the ping got through; never
/// addresses or check ids). Runs are one at a time, a few a minute per person, and audited.
/// </summary>
internal static class HealthChecksCompatEndpoints
{
    public const int RunsPerMinute = 6;

    public static void MapHealthChecksCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/plugins/healthchecks/settings", SettingsAsync).RequireCompatGroup(GroupLevels.CoAdmin);

        var plugin = api.MapGroup("/plugins/healthchecks").RequirePlugin(async http =>
            (await HealthChecksPluginSettings.ReadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted)).Enabled);
        plugin.MapGet("/run", RunAsync).RequireSameOrigin();
    }

    private static async Task<IResult> SettingsAsync(HttpContext http, HomePortDb db, SettingsStore store)
    {
        var settings = await HealthChecksPluginSettings.ReadAsync(store, http.RequestAborted);
        return PluginCompat.Form(
            PluginCompat.Input("HEALTHCHECKS-PingURL", "Ping URL", settings.PingUrl),
            PluginCompat.Switch("HEALTHCHECKS-401-enabled", "401 counts as up", settings.UnauthorizedIsUp),
            PluginCompat.Switch("HEALTHCHECKS-403-enabled", "403 counts as up", settings.ForbiddenIsUp),
            PluginCompat.GroupSelect("HEALTHCHECKS-Auth-include", "Minimum group to run the checks", settings.RunGroupId, await PluginCompat.GroupOptionsAsync(db, http.RequestAborted)),
            PluginCompat.Switch("HEALTHCHECKS-cron-run-enabled", "Run on a schedule", settings.CronEnabled),
            PluginCompat.Input("HEALTHCHECKS-cron-run-schedule", "Schedule (cron)", settings.CronSchedule));
    }

    private static async Task<IResult> RunAsync(HttpContext http, HomePortDb db, SettingsStore store, HealthChecksRunner runner, RequestLimits limits, TimeProvider time)
    {
        var caller = CompatCaller.From(http);
        var settings = await HealthChecksPluginSettings.ReadAsync(store, http.RequestAborted);
        if (caller.GroupId == GroupLevels.Guest || !caller.Meets(settings.RunGroupId))
        {
            return OrganizrResponse.NotAuthorized();
        }

        if (await SaveCheck.RefusalAsync(db, http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        var (run, error) = await StartAsync(caller, runner, limits, db, time, http.RequestAborted);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        return OrganizrResponse.Success(run!.Results.Select(r => new { name = r.Name, up = r.Up, detail = r.Detail, pinged = r.Pinged }).ToList(),
            "HealthChecks ran");
    }

    /// <summary>A run started by someone (the compat route or the admin page): limited per person and audited.</summary>
    internal static async Task<(HealthChecksRun? Run, AdminError? Error)> StartAsync(
        CurrentUser caller, HealthChecksRunner runner, RequestLimits limits, HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!limits.TryHit($"healthchecks-run:{caller.Id?.ToString(CultureInfo.InvariantCulture) ?? "api"}", RunsPerMinute, TimeSpan.FromMinutes(1)))
        {
            return (null, new AdminError(StatusCodes.Status429TooManyRequests, "That's a lot of runs. Wait a minute"));
        }

        var run = await runner.RunAsync(cancellationToken);
        if (!run.Ran)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, run.Problem!));
        }

        AdminAudit.Add(db, caller, time, "healthchecks.run", string.Create(CultureInfo.InvariantCulture,
            $"HealthChecks: {run.Results.Count} service(s), {run.Results.Count(r => !r.Up)} down, {run.Results.Count(r => !r.Pinged)} ping(s) failed"));
        await db.SaveChangesAsync(cancellationToken);
        return (run, null);
    }
}
