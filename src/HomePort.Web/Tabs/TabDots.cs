using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Auth;
using HomePort.Web.Gate.Proxy;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>The up/down dots (<see cref="Tab.Ping"/>) of every tab the gate checks, switched together on Admin &gt; Tabs.</summary>
internal static class TabDots
{
    /// <summary>
    /// The tabs in the menu whose app the gate checks (<see cref="PortalMenu.HealthRouteFor"/>), so whose dot would show
    /// something. <c>{domain}</c> is HomePort's own host here, as for anyone who opens it at its public address.
    /// </summary>
    public static List<Tab> Checked(IEnumerable<Tab> tabs, GateConfig gate)
    {
        if (!Uri.TryCreate(gate.PortalOrigin, UriKind.Absolute, out var portal))
        {
            return [];
        }

        var routes = gate.HealthRoutes;
        var anyone = new TabUrlContext(portal.Authority, "x", "x", "x", GroupLevels.User, "x");
        return [.. tabs.Where(tab =>
        {
            var url = string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url;
            return tab.Enabled && PortalMenu.KindOf(tab.Type, url) is TabKind.Iframe or TabKind.NewWindow &&
                   TabUrls.Safe(TabUrls.Substitute(url, anyone)) is { } address && Uri.TryCreate(portal, address, out var app) &&
                   PortalMenu.HealthRouteFor(app, routes, portal, gate.AppsAt(portal)) is not null;
        })];
    }

    /// <summary>Switches the dots of the tabs in <paramref name="ids"/> on or off, with one audit entry naming the ones that changed.</summary>
    public static async Task SetAsync(HomePortDb db, CurrentUser caller, TimeProvider time, IReadOnlyCollection<int> ids, bool on, CancellationToken cancellationToken)
    {
        var tabs = await db.Tabs.Where(tab => ids.Contains(tab.Id) && tab.Ping != on).OrderBy(tab => tab.Order).ThenBy(tab => tab.Id).ToListAsync(cancellationToken);
        if (tabs.Count == 0)
        {
            return;
        }

        foreach (var tab in tabs)
        {
            tab.Ping = on;
        }

        AdminAudit.Add(db, caller, time, "tab.dots",
            $"Up/down dots {(on ? "on" : "off")} for {HumanText.Count(tabs.Count, "tab")}: {string.Join(", ", tabs.Select(tab => $"{tab.Id} '{tab.Name}'"))}");
        await db.SaveChangesAsync(cancellationToken);
    }
}
