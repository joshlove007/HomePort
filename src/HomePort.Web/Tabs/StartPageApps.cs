using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Tabs;

/// <summary>
/// Gated apps shown without a tab (<see cref="GatedApp.ShowOnStartPage"/>): entries for the front door's start page and the
/// menu, for signed-in people the gate would let in. They're named after their address, since a gated app has no name.
/// </summary>
internal static class StartPageApps
{
    /// <summary>The entries for <paramref name="caller"/>, by name; an app one of their <paramref name="tabs"/> already opens is left out.</summary>
    public static IReadOnlyList<MenuTab> For(HttpContext http, CurrentUser caller, IReadOnlyList<MenuTab> tabs, IReadOnlyList<GateRoute> routes, GateHealth health, Uri portal)
    {
        // Guests don't: an app that skips sign-in would be named to anyone who loads HomePort's page.
        if (!caller.IsSignedIn)
        {
            return [];
        }

        var gateApps = http.RequestServices.GetRequiredService<GateConfig>().AppsAt(portal);
        var apps = routes.Where(route => route.ShowOnStartPage && !tabs.Any(tab => Opens(tab, route, portal, gateApps)))
            .Select(route => (Route: route, Address: new Uri(Address(route, portal, gateApps))))
            .Where(app => GateRules.LetsIn(http, app.Route, caller, PathString.FromUriComponent(app.Address)))
            .Select(app => (app.Route, app.Address, Name: Name(app.Route)))
            .ToList();
        var names = tabs.Select(tab => tab.Name).Concat(apps.Select(app => app.Name)).CountBy(name => name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        return [.. apps.Select(app => Entry(app.Route, app.Address, names[app.Name] > 1 ? app.Address.Authority + app.Address.AbsolutePath.TrimEnd('/') : app.Name, health))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Whether <paramref name="tab"/> already takes people to the app: made for it, or an address on it.</summary>
    private static bool Opens(MenuTab tab, GateRoute route, Uri portal, Uri apps) =>
        Uri.TryCreate(portal, tab.Url, out var url) && tab.Url is not null && PortalMenu.HealthRouteFor(url, [route], portal, apps) is not null;

    private static string Address(GateRoute route, Uri portal, Uri apps) =>
        route.PathPrefix is { } prefix ? $"{portal.GetLeftPart(UriPartial.Authority)}{prefix}/" : BarApps.OriginFor(route.Host, apps) + "/";

    /// <summary><c>home-assistant.example.com</c> is "Home Assistant"; in path mode <c>/home-assistant</c> is.</summary>
    internal static string Name(GateRoute route) =>
        BarScript.AppName(route.PathPrefix is { } prefix ? prefix.Trim('/').Split('/')[^1] : route.Host);

    // The id is the app's, negative so it's never a tab's: the dots are kept current by it (TabsEndpoints.HealthPath).
    private static MenuTab Entry(GateRoute route, Uri address, string name, GateHealth health)
    {
        // With the bar on, the app has its own way back, so it takes over the window like a tab set up that way.
        var tab = new Tab { Id = -route.Id, Name = name, Url = address.AbsoluteUri, Type = TabType.NewWindow, SameWindow = route.InjectBar, Enabled = true, Ping = true };
        return new MenuTab(tab, name, TabKind.NewWindow, address.AbsoluteUri, TabIcon.Fallback) { Health = TabReachability.ForMenu(route, health) };
    }
}
