using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Integrations.Netdata;

namespace HomePort.Web.Homepage.Widgets.Netdata;

/// <summary>The card's JSON (each chart's text and SVG geometry) and the compat route's data.</summary>
internal static partial class NetdataCard
{
    /// <summary>The stroke when a slot has no usable colour: the card's text colour, which its CSS sets to the theme's.</summary>
    public const string DefaultColour = "currentColor";

    /// <summary>The card. When every chart's query failed, a refused or unreadable answer and no answer are thrown (502).</summary>
    public static object Build(IReadOnlyList<NetdataSlot> slots, NetdataReading reading)
    {
        if (reading.Outcome != UpstreamOutcome.Ok)
        {
            throw new HttpRequestException("Netdata didn't return any chart data.");
        }

        return new
        {
            empty = slots.Count == 0,
            charts = slots.Select((slot, i) => Chart(slot, reading.Series.ElementAtOrDefault(i))).ToList(),
        };
    }

    /// <summary>
    /// The compat route's <c>data</c>: one entry per enabled slot with Organizr's slot settings and the current value (the
    /// newest point with data, null when there's none), its units, the value a gauge is full at, and the value as a
    /// percentage of that.
    /// </summary>
    public static object Compat(IReadOnlyList<NetdataSlot> slots, NetdataReading reading) =>
        slots.Select((slot, i) =>
        {
            var series = reading.Series.ElementAtOrDefault(i);
            var latest = Latest(series);
            var full = slot.Metric is null || series is null ? (double?)null : FullScale(slot.Metric, series);
            return new Dictionary<string, object?>
            {
                ["slot"] = slot.Number,
                ["title"] = slot.Settings.Title,
                ["chart"] = slot.Settings.Chart,
                ["data"] = slot.Settings.Data,
                ["colour"] = slot.Settings.Colour,
                ["size"] = slot.Settings.Size,
                ["sm"] = slot.Settings.Sm,
                ["md"] = slot.Settings.Md,
                ["lg"] = slot.Settings.Lg,
                ["value"] = latest,
                ["units"] = slot.Metric?.Units,
                ["max"] = full,
                ["percent"] = latest is { } value && full is > 0 ? Math.Round(Math.Clamp(value / full.Value, 0, 1) * 100, 1) : null,
            };
        }).ToList();

    private static object Chart(NetdataSlot slot, IReadOnlyList<double?>? series)
    {
        var style = Style(slot.Settings.Chart);
        var title = slot.Settings.Title.Trim().Length > 0 ? slot.Settings.Title.Trim()
            : NetdataMetrics.BuiltIn.TryGetValue(slot.Settings.Data.Trim(), out var builtIn) ? builtIn.Label
            : slot.Settings.Data.Trim();
        var hasData = series?.Any(value => value is not null) == true;
        // Netdata's newest point is often still empty while it collects it; the current value is the newest that has data.
        var latest = Latest(series);
        var problem = slot.Metric is null ? "Unknown data: check this chart's settings."
            : !hasData ? "No data."
            : null;
        var full = slot.Metric is null || series is null ? 1 : FullScale(slot.Metric, series);
        var oldestFirst = series?.Reverse().ToList() ?? [];
        return new
        {
            title,
            value = problem is null ? Format(latest!.Value, slot.Metric!.Units) : null,
            problem,
            gauge = style == "gauge",
            ring = style == "ring",
            line = style == "line",
            arc = problem is not null ? string.Empty
                : style == "ring" ? NetdataGraphics.Ring(latest!.Value / full)
                : NetdataGraphics.Gauge(latest!.Value / full),
            points = slot.Metric is not null && hasData && style == "line" ? NetdataGraphics.Line(oldestFirst, full) : string.Empty,
            colour = Colour(slot.Settings.Colour),
            small = Size(slot.Settings.Size) == "sm",
            large = Size(slot.Settings.Size) == "lg",
            hideSm = !slot.Settings.Sm,
            hideMd = !slot.Settings.Md,
            hideLg = !slot.Settings.Lg,
        };
    }

    /// <summary>The value a gauge is full at: the metric's own (100 for percentages), else the highest value in the window.</summary>
    internal static double FullScale(NetdataMetric metric, IReadOnlyList<double?> series) =>
        metric.Max ?? (series.Max() is { } peak && peak > 0 ? peak : 1);

    /// <summary>The newest point that has data (the series is newest first); empty points are skipped, never read as 0.</summary>
    internal static double? Latest(IReadOnlyList<double?>? series) => series?.FirstOrDefault(value => value is not null);

    /// <summary><c>ring</c> for Organizr's easy pie chart, <c>line</c> for line charts, else <c>gauge</c>.</summary>
    internal static string Style(string? chart)
    {
        var name = (chart ?? string.Empty).Trim().ToLowerInvariant();
        return name.Contains("pie", StringComparison.Ordinal) || name is "ring" or "donut" ? "ring"
            : name is "line" or "sparkline" or "dygraph" or "peity" ? "line"
            : "gauge";
    }

    internal static string Size(string? size) => (size ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "sm" or "small" => "sm",
        "lg" or "large" => "lg",
        _ => "md",
    };

    /// <summary>A hex colour (<c>#abc</c>, <c>#aabbcc</c>, with or without <c>#</c>) as <c>#aabbcc</c>, else <see cref="DefaultColour"/>.</summary>
    internal static string Colour(string? colour)
    {
        var text = (colour ?? string.Empty).Trim().TrimStart('#');
        if (!HexColour().IsMatch(text))
        {
            return DefaultColour;
        }

        return "#" + (text.Length == 3 ? string.Concat(text.Select(c => $"{c}{c}")) : text).ToLowerInvariant();
    }

    /// <summary>A value in its units: percentages, bytes from KiB/s, bits from kilobits/s, else the number and the units.</summary>
    internal static string Format(double value, string units) => units switch
    {
        "%" => value.ToString("0.0", CultureInfo.InvariantCulture) + "%",
        "KiB/s" => Scaled(value * 1024, 1024, ["B/s", "KiB/s", "MiB/s", "GiB/s", "TiB/s"]),
        "kilobits/s" => Scaled(value * 1000, 1000, ["bit/s", "kbit/s", "Mbit/s", "Gbit/s", "Tbit/s"]),
        "" => value.ToString("0.##", CultureInfo.InvariantCulture),
        _ => value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units,
    };

    private static string Scaled(double value, double step, string[] units)
    {
        var unit = 0;
        while (value >= step && unit < units.Length - 1)
        {
            value /= step;
            unit++;
        }

        return value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    [GeneratedRegex("^([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex HexColour();
}
