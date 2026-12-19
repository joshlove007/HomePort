using System.Globalization;
using HomePort.Integrations.PromPage;

namespace HomePort.Web.Homepage.Widgets.PromPage;

/// <summary>The card's JSON and the compat route's data: each service's name, group, status and uptime.</summary>
internal static class PromPageCard
{
    public const int MaxServices = 100;

    /// <summary>The card. A reading that failed for another reason than a refused token is thrown, so the card shows "couldn't be reached" (502).</summary>
    public static object Build(PromPageReading reading, PromPageSettings settings)
    {
        if (reading.Outcome is UpstreamOutcome.BadAnswer or UpstreamOutcome.Unreachable)
        {
            throw new HttpRequestException("PromPage didn't return its services.");
        }

        var refused = reading.Outcome == UpstreamOutcome.Refused;
        // Down first, PromPage's order within each.
        var services = reading.Services.OrderBy(s => s.Up).ToList();
        var hidden = services.Count - MaxServices;
        return new
        {
            title = settings.Header,
            showTitle = settings.HeaderToggle,
            compact = settings.Compact,
            failure = refused ? HomepageCardFailure.Credentials : null,
            problem = refused ? "PromPage didn't accept the token." : null,
            summary = refused ? null : Summary(reading.Services),
            empty = !refused && services.Count == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
            services = services.Take(MaxServices).Select(s => Row(s, settings.ShowUptime)).ToList(),
        };
    }

    /// <summary>The compat route's <c>data</c>: PromPage's services as its API gives them, and the display options.</summary>
    public static object Compat(PromPageReading reading, PromPageSettings settings) => new
    {
        services = reading.Services.Select(s => new { name = s.Name, group = s.Group, status = s.Up, uptime = s.Uptime }).ToList(),
        options = new
        {
            title = settings.Header,
            titleToggle = settings.HeaderToggle,
            compact = settings.Compact,
            showUptime = settings.ShowUptime,
        },
    };

    private static object Row(PromPageService service, bool showUptime)
    {
        var name = string.IsNullOrWhiteSpace(service.Name) ? "(unnamed)" : service.Name;
        var status = service.Up ? "Operational" : "Down";
        return new
        {
            name,
            group = string.IsNullOrEmpty(service.Group) || service.Group == "default" ? null : service.Group,
            status,
            symbol = service.Up ? "✓" : "✕",
            label = $"{name}: {status}",
            uptime = showUptime && service.Uptime is { } uptime ? Percent(uptime) : null,
            up = service.Up,
            down = !service.Up,
        };
    }

    private static string Summary(IReadOnlyList<PromPageService> services)
    {
        var down = services.Count(s => !s.Up);
        return services.Count == 0 ? "No services" : down == 0 ? "All systems operational" : $"{down} of {services.Count} down";
    }

    internal static string Percent(double uptime) =>
        (uptime >= 99.995 ? Math.Round(uptime, 0).ToString("0", CultureInfo.InvariantCulture)
            : (Math.Floor(uptime * 100) / 100).ToString("0.##", CultureInfo.InvariantCulture)) + "%";
}
