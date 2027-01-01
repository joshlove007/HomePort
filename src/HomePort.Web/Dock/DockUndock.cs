using HomePort.Web.Components.Admin;

namespace HomePort.Web.Dock;

/// <summary>
/// What undocking takes away, in plain words. The Dock spec has no way to tell the app (§10.7), so it also says where to
/// remove HomePort there.
/// </summary>
internal static class DockUndock
{
    public static UserConfirmation Question(string name, DockApp dock, bool followed, bool isShip)
    {
        var grants = DockRules.Tokens(dock.Grants);
        var surfaces = grants.Contains("surfaces") ? DockRules.Tokens(dock.Surfaces) : [];
        List<string> points = [];
        if (Places(surfaces) is { } places)
        {
            points.Add($"{name}'s cards disappear from {places}.");
        }

        List<string> bar = [];
        if (grants.Contains("sections"))
        {
            bar.Add("its sections in the top bar");
        }

        if (grants.Contains("search"))
        {
            bar.Add("its results in search");
        }

        if (grants.Contains("badge"))
        {
            bar.Add("the badge on its tab");
        }

        if (bar.Count > 0)
        {
            points.Add($"{name} loses {And(bar)}.");
        }

        if (followed)
        {
            points.Add($"HomePort still takes its people from {name}, but the buttons for a person or group open {name} in a new window" +
                       (grants.Contains("changes") ? ", and changes made there show up here later." : "."));
        }

        return new($"Undock {name}?", "The tab stays, as an ordinary tab with the same address. It happens right away, also when you cancel the tab's other changes.", "Undock")
        {
            Points = points,
            Afterwards = RemoveThere(name, isShip),
        };
    }

    public static string RemoveThere(string name, bool isShip) =>
        $"{name} isn't told, so remove HomePort there too: " + (isShip ? "in SHIP, open Settings, Docking and choose Unpair next to HomePort." : $"in {name}'s own settings, where it lists who may show it.");

    private static string? Places(IReadOnlyCollection<string> surfaces)
    {
        List<string> places = [];
        if (surfaces.Any(s => s.StartsWith("account.", StringComparison.Ordinal)))
        {
            places.Add("everybody's Account page");
        }

        if (surfaces.Contains("admin.user"))
        {
            places.Add("Admin > Users");
        }

        if (surfaces.Contains("admin.group"))
        {
            places.Add("Admin > Groups");
        }

        if (surfaces.Contains("rigging.wire"))
        {
            places.Add("adding a tab");
        }

        return places.Count == 0 ? null : And(places);
    }

    private static string And(List<string> parts) => parts.Count == 1 ? parts[0] : string.Join(", ", parts[..^1]) + " and " + parts[^1];
}
