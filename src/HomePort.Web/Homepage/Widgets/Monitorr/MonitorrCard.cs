using HomePort.Integrations.Monitorr;

namespace HomePort.Web.Homepage.Widgets.Monitorr;

/// <summary>The card's JSON and the compat route's data: each service's name, status, link and ping time.</summary>
internal static class MonitorrCard
{
    public const int MaxServices = 100;

    /// <summary>The card. A reading that failed is thrown, so the card shows "couldn't be reached" (502).</summary>
    public static object Build(MonitorrReading reading, MonitorrSettings settings, Dock.DockApps docks)
    {
        if (reading.Outcome != UpstreamOutcome.Ok)
        {
            throw new HttpRequestException("Monitorr didn't return its service list.");
        }

        var services = reading.Services.OrderBy(s => Severity(s.Status)).ToList();
        var hidden = services.Count - MaxServices;
        return new
        {
            title = settings.Header,
            showTitle = settings.HeaderToggle,
            compact = settings.Compact,
            summary = Summary(reading.Services),
            empty = services.Count == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
            services = services.Take(MaxServices).Select(service => Row(service, docks)).ToList(),
        };
    }

    /// <summary>The compat route's <c>data</c>: the services and the display options.</summary>
    public static object Compat(MonitorrReading reading, MonitorrSettings settings) => new
    {
        services = reading.Services.Select(s => new { name = s.Name, status = s.Status, statusText = StatusText(s.Status), link = s.Link, ping = s.PingMs }).ToList(),
        options = new
        {
            title = settings.Header,
            titleToggle = settings.HeaderToggle,
            compact = settings.Compact,
        },
    };

    private static object Row(MonitorrService service, Dock.DockApps docks)
    {
        var name = string.IsNullOrWhiteSpace(service.Name) ? "(unnamed)" : service.Name;
        return new
        {
            name,
            status = StatusText(service.Status),
            symbol = service.Status switch
            {
                "online" => "✓",
                "offline" => "✕",
                _ => "!",
            },
            label = $"{name}: {StatusText(service.Status)}",
            link = docks.Outside(service.Link),
            ping = service.PingMs is { } ms ? $"{ms} ms" : null,
            online = service.Status == "online",
            offline = service.Status == "offline",
            unresponsive = service.Status == "unresponsive",
        };
    }

    private static string Summary(IReadOnlyList<MonitorrService> services)
    {
        var online = services.Count(s => s.Status == "online");
        var offline = services.Count(s => s.Status == "offline");
        var others = services.Count - online - offline;
        var text = $"{online} online · {offline} offline";
        return others > 0 ? $"{text} · {others} unresponsive" : text;
    }

    /// <summary>Offline first, then unresponsive, then online; Monitorr's order within each.</summary>
    private static int Severity(string status) => status switch
    {
        "offline" => 0,
        "unresponsive" => 1,
        _ => 2,
    };

    internal static string StatusText(string status) => status switch
    {
        "online" => "Online",
        "offline" => "Offline",
        _ => "Unresponsive",
    };
}
