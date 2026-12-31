using System.Diagnostics;
using System.Globalization;
using System.Text;
using HomePort.Data;
using HomePort.Web.Admin.Overview;
using HomePort.Web.ApiTokens;
using HomePort.Web.Homepage;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Settings;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HomePort.Web.Health;

/// <summary>
/// HomePort's own metrics in Prometheus' text format at <see cref="Path"/>, for an API token with
/// <see cref="ApiTokenScopes.MetricsRead"/> (docs/deploy.md "Monitoring"). Counts only: no names, addresses or settings.
/// </summary>
internal static class HomePortMetrics
{
    public const string Path = "/metrics";

    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    public static async Task<IResult> GetAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // A scraper wants the status code, not the people's status page.
        http.Features.Get<IStatusCodePagesFeature>()?.Enabled = false;
        http.Response.Headers.CacheControl = "no-store";
        if (ApiTokenAuth.Presented(http.Request) is not { } token || await ApiTokenAuth.CheckAsync(http, token, cancellationToken) is not { } caller)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.Unauthorized();
        }

        if (!caller.Scopes.Contains(ApiTokenScopes.MetricsRead))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Text(await ReadAsync(http.RequestServices, cancellationToken), ContentType);
    }

    internal static async Task<string> ReadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var ready = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync(HealthSetup.IsReadyCheck, cancellationToken);
        var users = await db.Users.AsNoTracking()
            .GroupBy(user => new { user.Disabled, user.Locked })
            .Select(group => new { group.Key.Disabled, group.Key.Locked, Count = group.Count() })
            .ToListAsync(cancellationToken);
        var sessions = await db.Sessions.CountAsync(session => !session.Revoked && session.Expires > now, cancellationToken);
        var tabs = await db.Tabs.CountAsync(tab => tab.Enabled, cancellationToken);
        var gatedApps = await db.GatedApps.CountAsync(app => app.Enabled, cancellationToken);
        var tokens = await db.ApiTokens.CountAsync(t => t.Revoked == null && t.Expires > now, cancellationToken);
        var due = await CredentialReminders.FindAsync(db, services.GetRequiredService<HomepageWidgets>(), now, cancellationToken);
        var databasePath = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        var update = services.GetRequiredService<UpdateCheck>().Notice;
        var prints = await services.GetRequiredService<WidgetPrints>().ReadAllAsync(db, cancellationToken);
        var widgetsOn = await db.HomepageItems.AsNoTracking().Where(item => item.Enabled).Select(item => item.Type).Distinct().ToListAsync(cancellationToken);
        if (await HomepageTab.IsOffAsync(db, services.GetRequiredService<SettingsStore>(), cancellationToken))
        {
            widgetsOn.Clear();
        }

        var loads = services.GetRequiredService<WidgetHealth>().Snapshot();
        using var process = Process.GetCurrentProcess();

        var text = new StringBuilder();
        Gauge(text, "homeport_build_info", "HomePort's version and build commit.", 1,
            $"version=\"{Label(HomePortVersion.Text)}\",commit=\"{Label(HomePortVersion.Commit)}\"");
        Gauge(text, "homeport_start_time_seconds", "When this HomePort process started, in Unix time.",
            new DateTimeOffset(AdminOverview.Started()).ToUnixTimeSeconds());
        Gauge(text, "homeport_ready", "1 while HomePort is ready (the database answers), else 0.", ready.Status == HealthStatus.Healthy ? 1 : 0);
        Help(text, "homeport_users", "Accounts by state.", "gauge");
        Line(text, "homeport_users", users.Where(u => !u.Disabled && !u.Locked).Sum(u => u.Count), "state=\"active\"");
        Line(text, "homeport_users", users.Where(u => u.Locked && !u.Disabled).Sum(u => u.Count), "state=\"locked\"");
        Line(text, "homeport_users", users.Where(u => u.Disabled).Sum(u => u.Count), "state=\"disabled\"");
        Gauge(text, "homeport_sessions_active", "Sign-in sessions that haven't expired or been revoked.", sessions);
        Gauge(text, "homeport_tabs_enabled", "Tabs in the portal's menu.", tabs);
        Gauge(text, "homeport_gated_apps_enabled", "Apps behind the built-in gate.", gatedApps);
        Gauge(text, "homeport_api_tokens_active", "API tokens that haven't expired or been revoked.", tokens);
        Gauge(text, "homeport_credentials_due", "API tokens about to expire and stored credentials a year old (see the admin Overview).", due.Count);
        Gauge(text, "homeport_homepage_widgets_failing", "Homepage widgets that are on and whose latest data load with the settings they have now failed.",
            widgetsOn.Count(type => loads.GetValueOrDefault(type)?.LoadFailingWith(prints.GetValueOrDefault(type)) == true));
        Gauge(text, "homeport_security_alerts_pending", "Security alerts waiting to be delivered.", services.GetRequiredService<SecurityAlertSender>().Pending().Count);
        Gauge(text, "homeport_update_available", "1 when Docker Hub has a newer HomePort image than this one (checked daily).", update is null ? 0 : 1);
        Gauge(text, "homeport_database_size_bytes", "The database file and its write-ahead log.", AdminOverview.DatabaseBytes(databasePath));
        Gauge(text, "process_resident_memory_bytes", "Resident memory size in bytes.", process.WorkingSet64);
        Help(text, "process_cpu_seconds_total", "Total user and system CPU time spent in seconds.", "counter");
        Line(text, "process_cpu_seconds_total", process.TotalProcessorTime.TotalSeconds);
        Gauge(text, "dotnet_gc_heap_size_bytes", "Bytes in use on the .NET heap.", GC.GetTotalMemory(forceFullCollection: false));
        return text.ToString();
    }

    private static void Gauge(StringBuilder text, string name, string help, double value, string? labels = null)
    {
        Help(text, name, help, "gauge");
        Line(text, name, value, labels);
    }

    private static void Help(StringBuilder text, string name, string help, string type) =>
        text.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n')
            .Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');

    private static void Line(StringBuilder text, string name, double value, string? labels = null)
    {
        text.Append(name);
        if (labels is not null)
        {
            text.Append('{').Append(labels).Append('}');
        }

        text.Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }

    private static string Label(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}
