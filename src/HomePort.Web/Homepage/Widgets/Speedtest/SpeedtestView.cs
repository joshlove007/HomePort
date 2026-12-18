using System.Globalization;
using System.Text;
using System.Text.Json;
using HomePort.Integrations.Speedtest;
using SpeedtestHistoryRow = HomePort.Web.Plugins.Speedtest.SpeedtestHistoryRow;

namespace HomePort.Web.Homepage.Widgets.Speedtest;

/// <summary>
/// Turns Speedtest-Tracker's answer into what the card shows (formatted values, the stats table, the chart's polyline
/// points) and into the Organizr-compatible <c>data</c>. Values are as the tracker reports them: Mbit/s and ms, as
/// numbers or numeric strings depending on its version.
/// </summary>
internal static class SpeedtestView
{
    public const int ChartWidth = 100;

    public const int ChartHeight = 32;

    /// <summary>The card's JSON for the HomePort data route. Never includes the URL or anything else from the settings but the title.</summary>
    public static object Card(SpeedtestSettings settings, JsonElement body, IReadOnlyList<SpeedtestPoint> history)
    {
        var current = Object(body, "data");
        var stats = new List<object>();
        foreach (var (label, _, names) in StatBlocks)
        {
            if (names.Select(name => Object(body, name)).FirstOrDefault(block => block is not null) is { } block)
            {
                stats.Add(Stat(label, Number(block, "download"), Number(block, "upload"), Number(block, "ping")));
            }
        }

        var failed = current is { } test && test.TryGetProperty("failed", out var flag) && flag.ValueKind == JsonValueKind.True;
        return Shape(settings, Number(current, "download"), Number(current, "upload"), Number(current, "ping"), failed, TestedAt(current), stats, history, note: null);
    }

    /// <summary>
    /// The card from the Speedtest plugin's stored results, <paramref name="results"/> being the caller's own, newest
    /// first. The plugin measures the link between the browser and HomePort, so the card says so.
    /// </summary>
    public static object PluginCard(SpeedtestSettings settings, IReadOnlyList<SpeedtestHistoryRow> results)
    {
        var history = results.Reverse().Select(r => new SpeedtestPoint(r.Id.ToString(CultureInfo.InvariantCulture), r.DownloadMbps, r.UploadMbps)).ToList();
        var stats = results.Count < 2 ? [] : new List<object>
        {
            Stat("Average", results.Average(r => r.DownloadMbps), results.Average(r => r.UploadMbps), results.Average(r => r.PingMs)),
            Stat("Maximum", results.Max(r => r.DownloadMbps), results.Max(r => r.UploadMbps), results.Max(r => r.PingMs)),
            Stat("Minimum", results.Min(r => r.DownloadMbps), results.Min(r => r.UploadMbps), results.Min(r => r.PingMs)),
        };
        var latest = results.Count > 0 ? results[0] : null;
        var testedAt = latest is null ? null : new DateTimeOffset(DateTime.SpecifyKind(latest.Time, DateTimeKind.Utc)).ToString("O", CultureInfo.InvariantCulture);
        var note = latest is null
            ? "No results yet. Run the speed test from your user menu."
            : "Your connection to HomePort, from the speed test in your user menu.";
        return Shape(settings, latest?.DownloadMbps, latest?.UploadMbps, latest?.PingMs, failed: false, testedAt, stats, history, note);
    }

    private static object Stat(string label, double? download, double? upload, double? ping) =>
        new { label, download = Format(download), upload = Format(upload), ping = Format(ping) };

    private static object Shape(
        SpeedtestSettings settings, double? download, double? upload, double? ping, bool failed, string? testedAt,
        List<object> stats, IReadOnlyList<SpeedtestPoint> history, string? note)
    {
        var peak = history.Count == 0 ? 0 : history.Max(p => Math.Max(p.Download, p.Upload));
        return new
        {
            title = settings.Header,
            showTitle = settings.HeaderToggle && !string.IsNullOrWhiteSpace(settings.Header),
            download = Format(download),
            upload = Format(upload),
            ping = Format(ping),
            failed,
            testedAt,
            note,
            stats,
            chart = new
            {
                show = history.Count >= 2,
                download = Points(history.Select(p => p.Download).ToList(), peak),
                upload = Points(history.Select(p => p.Upload).ToList(), peak),
                peak = Format(peak),
                tests = history.Count,
            },
        };
    }

    /// <summary>
    /// <c>data</c> of <c>/api/v2/homepage/speedtest/data</c>: the tracker's <c>data</c> as is under <c>data.current</c>,
    /// its <c>average</c>/<c>max</c>/<c>maximum</c>/<c>minimum</c> when present, and the title options.
    /// </summary>
    public static object Compat(SpeedtestSettings settings, JsonElement body)
    {
        var data = new Dictionary<string, object?> { ["current"] = body.TryGetProperty("data", out var current) ? current : null };
        foreach (var (_, key, names) in StatBlocks)
        {
            if (names.FirstOrDefault(name => body.TryGetProperty(name, out _)) is { } name)
            {
                data[key] = body.GetProperty(name);
            }
        }

        return new { data, options = new { title = settings.Header, titleToggle = settings.HeaderToggle } };
    }

    /// <summary>The latest test as a chart point, or null when it failed or can't be told apart from others.</summary>
    public static SpeedtestPoint? PointOf(JsonElement body)
    {
        if (Object(body, "data") is not { } test ||
            (test.TryGetProperty("failed", out var failed) && failed.ValueKind == JsonValueKind.True) ||
            Number(test, "download") is not { } download || Number(test, "upload") is not { } upload)
        {
            return null;
        }

        var id = Text(test, "id") ?? Text(test, "created_at");
        return id is null ? null : new SpeedtestPoint(id, download, upload);
    }

    /// <summary>A polyline's <c>points</c> in a <see cref="ChartWidth"/> x <see cref="ChartHeight"/> box, oldest on the left.</summary>
    internal static string Points(IReadOnlyList<double> values, double peak)
    {
        if (values.Count < 2)
        {
            return string.Empty;
        }

        var scale = peak > 0 ? peak : 1;
        var text = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            var x = i * (double)ChartWidth / (values.Count - 1);
            // One unit of margin top and bottom so the line isn't cut by the box.
            var y = ChartHeight - 1 - (Math.Clamp(values[i], 0, scale) / scale * (ChartHeight - 2));
            text.Append(CultureInfo.InvariantCulture, $"{(i == 0 ? "" : " ")}{x:0.#},{y:0.#}");
        }

        return text.ToString();
    }

    internal static string Format(double? value) =>
        value is not { } number ? "–" : number.ToString(Math.Abs(number) >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture);

    internal static double? Number(JsonElement? element, string name)
    {
        if (element is not { } value || !value.TryGetProperty(name, out var property))
        {
            return null;
        }

        var number = property.ValueKind switch
        {
            JsonValueKind.Number => property.GetDouble(),
            JsonValueKind.String when double.TryParse(property.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => double.NaN,
        };
        return double.IsFinite(number) ? number : null;
    }

    /// <summary>The stats rows: label on the card, key in the compat data, the tracker's names for it.</summary>
    private static readonly (string Label, string Key, string[] Names)[] StatBlocks =
    [
        ("Average", "average", ["average"]),
        ("Maximum", "maximum", ["maximum", "max"]),
        ("Minimum", "minimum", ["minimum"]),
    ];

    private static JsonElement? Object(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Object
            ? property
            : null;

    private static string? Text(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var property) ? null
        : property.ValueKind is JsonValueKind.Number or JsonValueKind.String ? property.ToString()
        : null;

    /// <summary><c>created_at</c> as ISO 8601; a time without an offset is taken as UTC.</summary>
    private static string? TestedAt(JsonElement? test) =>
        test is { } value && Text(value, "created_at") is { } text &&
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            : null;
}
