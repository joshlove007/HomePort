using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>A docked app's own page for something on one of HomePort's admin pages (protocol §11.5), opened in its tab.</summary>
public sealed record DockManageLink(string TabName, ShipLink Link);

/// <summary>
/// The manage links of whatever apps are docked, for admin pages that aren't about SHIP's directory
/// (<see cref="ShipDock"/> has those). They grant nothing: the app decides who may do what there.
/// </summary>
internal static class DockManageLinks
{
    /// <summary>
    /// One link for each docked app that has the page <paramref name="page"/> picks (from its links and its origin), from the manifest an Admin agreed to,
    /// for a tab <paramref name="caller"/> can open. While HomePort follows SHIP it knows who SHIP's admins are, and nobody
    /// else gets SHIP's.
    /// </summary>
    public static async Task<IReadOnlyList<DockManageLink>> FindAsync(IServiceProvider services, CurrentUser caller, Func<DockManage, string, string?> page, string? back, CancellationToken cancellationToken)
    {
        if (!caller.Meets(GroupLevels.CoAdmin))
        {
            return [];
        }

        var db = services.GetRequiredService<HomePortDb>();
        var apps = (await DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken)).Apps;
        if (apps.Count == 0)
        {
            return [];
        }

        var followed = await ShipMode.AddressAsync(db, cancellationToken) is { } issuer && Uri.TryCreate(issuer, UriKind.Absolute, out var address) ? DockRules.Origin(address) : null;
        var ids = apps.Keys.ToList();
        var tabs = await db.Tabs.AsNoTracking().Where(t => t.Enabled && ids.Contains(t.Id)).ToListAsync(cancellationToken);
        var links = new List<DockManageLink>();
        foreach (var tab in TabVisibility.Visible(tabs, caller.GroupId).OrderBy(t => t.Id))
        {
            var app = apps[tab.Id];
            if (!DockApps.Applies(tab, app) || DockManifest.FromSnapshot(app.Manifest, app.Origin) is not { } manifest ||
                DockRules.Path(page(DockHeldLinks.Shown(app, manifest), app.Origin), app.Origin) is not { } path || await DockGate.CurrentAsync(services, app, cancellationToken) is not null ||
                (app.Origin == followed && !(await services.GetRequiredService<ShipRoles>().AccessAsync(db, caller.Id, cancellationToken)).SeesButtons))
            {
                continue;
            }

            links.Add(new DockManageLink(tab.Name, ShipLink.InTab(tab.Name, path, back)));
        }

        return links;
    }
}
