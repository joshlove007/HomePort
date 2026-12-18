using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.Netdata;

/// <summary>
/// What a chart slot asks Netdata for: one chart, the dimensions to add up (empty is all of them), whether to ask for
/// percentages of the chart's total (<c>options=percentage</c>), the units of the result and the value a gauge is full at
/// (null: the highest value in the window).
/// </summary>
public sealed record NetdataMetric(string Chart, string Dimensions, bool Percentage, string Units, double? Max);

/// <summary>
/// The metrics a slot can show. The built-in ones use the charts every Netdata agent has (from Netdata's public chart
/// reference); the rest are the admin's custom charts. Names and dimension patterns are checked against narrow patterns
/// before they're ever put in a query.
/// </summary>
public static partial class NetdataMetrics
{
    public const int MaxCustom = 50;

    public static readonly IReadOnlyDictionary<string, (string Label, NetdataMetric Metric)> BuiltIn =
        new Dictionary<string, (string, NetdataMetric)>(StringComparer.OrdinalIgnoreCase)
        {
            ["cpu"] = ("CPU", new NetdataMetric("system.cpu", string.Empty, false, "%", 100)),
            ["ram"] = ("RAM used", new NetdataMetric("system.ram", "used", true, "%", 100)),
            ["swap"] = ("Swap used", new NetdataMetric("mem.swap", "used", true, "%", 100)),
            ["disk-space"] = ("Disk space used (/)", new NetdataMetric("disk_space._", "used", true, "%", 100)),
            ["disk-read"] = ("Disk read", new NetdataMetric("system.io", "in", false, "KiB/s", null)),
            ["disk-write"] = ("Disk write", new NetdataMetric("system.io", "out", false, "KiB/s", null)),
            ["net-in"] = ("Network in", new NetdataMetric("system.net", "received", false, "kilobits/s", null)),
            ["net-out"] = ("Network out", new NetdataMetric("system.net", "sent", false, "kilobits/s", null)),
            ["load"] = ("Load (1 min)", new NetdataMetric("system.load", "load1", false, string.Empty, null)),
        };

    /// <summary>The metric <paramref name="data"/> names: a built-in one, else a custom chart; null when it's neither (or unreadable).</summary>
    public static NetdataMetric? Find(string? data, JsonObject? custom)
    {
        var name = data?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return null;
        }

        if (BuiltIn.TryGetValue(name, out var builtIn))
        {
            return builtIn.Metric;
        }

        return Custom(custom).TryGetValue(name, out var metric) ? metric : null;
    }

    /// <summary>The custom charts that are valid, at most <see cref="MaxCustom"/>; anything malformed is left out.</summary>
    public static Dictionary<string, NetdataMetric> Custom(JsonObject? custom)
    {
        var metrics = new Dictionary<string, NetdataMetric>(StringComparer.OrdinalIgnoreCase);
        if (custom is null)
        {
            return metrics;
        }

        try
        {
            foreach (var (name, value) in custom)
            {
                if (metrics.Count >= MaxCustom)
                {
                    break;
                }

                if (name.Length is > 0 and <= 50 && !BuiltIn.ContainsKey(name) && Parse(value) is { } metric)
                {
                    metrics.TryAdd(name, metric);
                }
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
        {
            // A repeated property name throws when the object is first read; such a setting has no usable custom charts.
            return [];
        }

        return metrics;
    }

    /// <summary>Whether every entry of <paramref name="custom"/> is a chart HomePort can query, and there are at most <see cref="MaxCustom"/>.</summary>
    public static bool AllValid(JsonObject? custom)
    {
        try
        {
            return custom is not null && custom.Count <= MaxCustom && Custom(custom).Count == custom.Count;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // A repeated property name throws when the object is first read.
            return false;
        }
    }

    /// <summary>Whether a chart id is safe to query (letters, digits, <c>._-</c>, as Netdata's ids are).</summary>
    public static bool IsChart(string? chart) => chart is not null && ChartPattern().IsMatch(chart);

    /// <summary>Whether a dimension pattern is safe to query (names, <c>|</c>, <c>*</c> and <c>!</c> as in Netdata's simple patterns).</summary>
    public static bool IsDimensions(string? dimensions) => dimensions is not null && DimensionsPattern().IsMatch(dimensions);

    private static NetdataMetric? Parse(JsonNode? value)
    {
        if (value is not JsonObject definition)
        {
            return null;
        }

        var chart = Text(definition["chart"]);
        var dimensions = Text(definition["dimensions"]);
        var units = Text(definition["units"]);
        if (!IsChart(chart) || !IsDimensions(dimensions) || units.Length > 20)
        {
            return null;
        }

        var percentage = definition["percentage"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on;
        double? max = definition["max"] is JsonValue number && number.TryGetValue<double>(out var full) && double.IsFinite(full) && full > 0 ? full : null;
        return new NetdataMetric(chart, dimensions, percentage, units, max);
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty;

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,200}$")]
    private static partial Regex ChartPattern();

    [GeneratedRegex("^[A-Za-z0-9_.|*! -]{0,200}$")]
    private static partial Regex DimensionsPattern();
}
