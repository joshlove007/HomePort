using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.SelfService;

namespace HomePort.Web.Plugins.ShuckStop;

/// <summary>Organizr's ShuckStop routes (docs/spec/api/index.md, "plugin:shuck-stop"): the settings form and "run now" (level 1).</summary>
internal static class ShuckStopCompatEndpoints
{
    public const int RunsPerMinute = 4;

    public static void MapShuckStopCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/plugins/shuck-stop/settings", SettingsAsync).RequireCompatGroup(GroupLevels.CoAdmin);

        var plugin = api.MapGroup("/plugins/shuck-stop").RequirePlugin(async http =>
            (await ShuckStopSettings.ReadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted)).Enabled);
        plugin.MapGet("/run", RunAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
    }

    private static async Task<IResult> SettingsAsync(HttpContext http, SettingsStore store)
    {
        var settings = await ShuckStopSettings.ReadAsync(store, http.RequestAborted);
        var options = new List<object>
        {
            PluginCompat.Input("SHUCKSTOP-emails", "Email the deals to", settings.Emails),
            PluginCompat.Switch("SHUCKSTOP-easystore", "WD easystore", settings.Easystore),
            PluginCompat.Switch("SHUCKSTOP-my-book", "WD My Book", settings.MyBook),
            PluginCompat.Switch("SHUCKSTOP-elements", "WD Elements", settings.Elements),
        };
        options.AddRange(ShuckStopSettings.Capacities.Select(tb =>
            PluginCompat.Switch(string.Create(CultureInfo.InvariantCulture, $"SHUCKSTOP-{tb}"), string.Create(CultureInfo.InvariantCulture, $"{tb} TB"), settings.Watches(tb))));
        options.Add(PluginCompat.Switch("SHUCKSTOP-cron-run-enabled", "Run on a schedule", settings.CronEnabled));
        options.Add(PluginCompat.Input("SHUCKSTOP-cron-run-schedule", "Schedule (cron)", settings.CronSchedule));
        return PluginCompat.Form([.. options]);
    }

    private static async Task<IResult> RunAsync(HttpContext http, HomePortDb db, ShuckStopRunner runner, RequestLimits limits, TimeProvider time)
    {
        if (await SaveCheck.RefusalAsync(db, http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        var (run, error) = await StartAsync(CompatCaller.From(http), runner, limits, db, time, http.RequestAborted);
        return error is not null
            ? error.ToCompatResult()
            : OrganizrResponse.Success(new { deals = run!.Deals, matches = run.Matches.Count, newMatches = run.NewMatches, queued = run.Queued }, "ShuckStop ran");
    }

    /// <summary>A run started by someone: limited per person and audited.</summary>
    internal static async Task<(ShuckStopRun? Run, AdminError? Error)> StartAsync(
        CurrentUser caller, ShuckStopRunner runner, RequestLimits limits, HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!limits.TryHit($"shuckstop-run:{caller.Id?.ToString(CultureInfo.InvariantCulture) ?? "api"}", RunsPerMinute, TimeSpan.FromMinutes(1)))
        {
            return (null, new AdminError(StatusCodes.Status429TooManyRequests, "That's a lot of runs. Wait a minute"));
        }

        var run = await runner.RunAsync(cancellationToken);
        AdminAudit.Add(db, caller, time, run.Ran ? "shuckstop.run" : "shuckstop.run-failed", run.Ran
            ? string.Create(CultureInfo.InvariantCulture, $"ShuckStop: {run.Deals} deal(s), {run.Matches.Count} watched, {run.NewMatches} new, {run.Queued} email(s) queued")
            : $"ShuckStop: {run.Problem}");
        await db.SaveChangesAsync(cancellationToken);
        return run.Ran ? (run, null) : (null, new AdminError(StatusCodes.Status409Conflict, run.Problem!));
    }
}
