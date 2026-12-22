using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// Runs the frame check (<see cref="FrameCheck"/>) on saved iframe tabs after an admin added or changed one, or after an
/// import, so a tab whose app refuses to be framed gets its hint (<see cref="TabFrameHints"/>) and its card without
/// anyone pressing Check. One tab at a time, only enabled iframe tabs with a plain http(s) address (no URL variables;
/// the check itself never contacts loopback or metadata addresses), and one audit entry for the run.
/// </summary>
internal static partial class TabFrameSweep
{
    /// <summary>Starts <see cref="RunAsync"/> in the background; a failure is logged, never thrown at the caller.</summary>
    public static void Start(IServiceScopeFactory scopes, CurrentUser caller, Uri portal, IReadOnlyCollection<int>? tabIds, string after) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(scopes, caller, portal, tabIds, after, CancellationToken.None);
            }
            catch (Exception exception)
            {
                await using var scope = scopes.CreateAsyncScope();
                LogFailed(scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TabFrameSweep)), after, exception.GetType().Name);
            }
        });

    /// <summary>
    /// Checks <paramref name="tabIds"/> (all iframe tabs when null) as they'd be framed by a portal on
    /// <paramref name="portal"/>, records each verdict and audits the run as <paramref name="caller"/>.
    /// </summary>
    public static async Task RunAsync(IServiceScopeFactory scopes, CurrentUser caller, Uri portal, IReadOnlyCollection<int>? tabIds, string after, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var query = db.Tabs.AsNoTracking().Where(t => t.Type == TabType.Iframe && t.Enabled);
        if (tabIds is not null)
        {
            query = query.Where(t => tabIds.Contains(t.Id));
        }

        var tabs = await query.Select(t => new { t.Id, t.Url }).ToListAsync(cancellationToken);
        var check = services.GetRequiredService<FrameCheck>();
        var settings = services.GetRequiredService<SettingsStore>();
        var checkedCount = 0;
        var refusing = 0;
        foreach (var tab in tabs)
        {
            // An app on the viewer's own computer is never contacted, and an http:// one there isn't mixed content for
            // browsers (portal.js lets people show it), so a check could only record a wrong "blocked".
            if (!TabFrameHints.Rememberable(tab.Url) || !FrameCheck.IsCheckableUrl(tab.Url, out var address) || IsLoopback(address))
            {
                continue;
            }

            var result = await check.CheckAsync(tab.Url, portal, cancellationToken);
            await TabFrameHints.RecordAsync(db, settings, tab.Id, tab.Url, portal, result.Verdict, cancellationToken);
            checkedCount++;
            refusing += result.Verdict == FrameVerdict.Blocked ? 1 : 0;
        }

        if (checkedCount > 0)
        {
            AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "tab.framecheck",
                $"Frame check after {after}: {checkedCount} tab(s), {refusing} can't be shown inside HomePort");
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>The hosts browsers treat as this computer: localhost, *.localhost and loopback addresses (portal.js's list).</summary>
    internal static bool IsLoopback(Uri address) =>
        address.IsLoopback || address.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(EventId = 1401, Level = LogLevel.Warning, Message = "Frame check after {After} stopped ({Error})")]
    private static partial void LogFailed(ILogger logger, string after, string error);
}
