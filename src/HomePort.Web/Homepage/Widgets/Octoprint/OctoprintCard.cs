using System.Globalization;
using HomePort.Integrations.OctoPrint;

namespace HomePort.Web.Homepage.Widgets.Octoprint;

/// <summary>The card's JSON and the compat route's data: the job's state, file, progress and times, and the temperatures.</summary>
internal static class OctoprintCard
{
    /// <summary>The card. A reading that failed for another reason than a refused key is thrown, so the card shows "couldn't be reached" (502).</summary>
    public static object Build(OctoprintReading reading, OctoPrintSettings settings)
    {
        if (reading.Outcome is UpstreamOutcome.BadAnswer or UpstreamOutcome.Unreachable)
        {
            throw new HttpRequestException("OctoPrint didn't return a readable job.");
        }

        if (reading.Status is not { } status)
        {
            return new
            {
                title = settings.Header,
                showTitle = settings.HeaderToggle,
                failure = HomepageCardFailure.Credentials,
                problem = "OctoPrint didn't accept the API key.",
            };
        }

        var tone = Tone(status);
        var hasJob = status.File is not null;
        return new
        {
            title = settings.Header,
            showTitle = settings.HeaderToggle,
            state = status.State,
            ok = tone == "ok",
            warn = tone == "warn",
            error = tone == "error",
            idle = tone == "idle",
            offline = status.Printer is null,
            hasJob,
            file = status.File,
            progress = hasJob ? Math.Round(status.Completion ?? 0, 1) : (double?)null,
            progressText = hasJob && status.Completion is { } done ? Math.Floor(done).ToString("0", CultureInfo.InvariantCulture) + "%" : null,
            elapsed = hasJob && status.PrintTime is { } elapsed ? Duration(elapsed) : null,
            left = hasJob && status.PrintTimeLeft is { } left && status.Printer is { Printing: true } or { Paused: true } or { Pausing: true } ? Duration(left) : null,
            temperatures = Temperatures(status.Temperatures ?? []),
        };
    }

    /// <summary>
    /// The compat route's <c>data</c>: OctoPrint's own shapes, cut down to what the card shows (<c>job</c> as
    /// <c>/api/job</c> answers, <c>printer</c> as <c>/api/printer</c> or null with no printer connected), and the title options.
    /// </summary>
    public static object Compat(OctoPrintStatus status, OctoPrintSettings settings) => new
    {
        job = new
        {
            job = new
            {
                file = new { name = status.File, size = status.FileSize },
                estimatedPrintTime = status.EstimatedPrintTime,
            },
            progress = new { completion = status.Completion, printTime = status.PrintTime, printTimeLeft = status.PrintTimeLeft },
            state = status.State,
        },
        printer = status.Printer is not { } flags ? null : new
        {
            state = new
            {
                text = status.State,
                flags = new
                {
                    operational = flags.Operational,
                    printing = flags.Printing,
                    paused = flags.Paused,
                    pausing = flags.Pausing,
                    cancelling = flags.Cancelling,
                    error = flags.Error,
                    ready = flags.Ready,
                },
            },
            temperature = (status.Temperatures ?? []).ToDictionary(t => t.Name, t => new { actual = t.Actual, target = t.Target }),
        },
        options = new { title = settings.Header, titleToggle = settings.HeaderToggle },
    };

    /// <summary>
    /// The state dot's colour: red for an error, amber while pausing, paused or cancelling, green while printing or ready,
    /// muted with no printer connected.
    /// </summary>
    internal static string Tone(OctoPrintStatus status) => status.Printer switch
    {
        { Error: true } => "error",
        { Paused: true } or { Pausing: true } or { Cancelling: true } => "warn",
        { Printing: true } or { Operational: true } => "ok",
        _ when status.State?.Contains("error", StringComparison.OrdinalIgnoreCase) == true => "error",
        _ => "idle",
    };

    private static List<object> Temperatures(IReadOnlyList<OctoPrintTemperature> temperatures)
    {
        var tools = temperatures.Count(t => t.Name.StartsWith("tool", StringComparison.Ordinal));
        return [.. temperatures
            .OrderBy(t => t.Name.StartsWith("tool", StringComparison.Ordinal) ? 0 : t.Name == "bed" ? 1 : 2)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .Select(t =>
            {
                var name = Heater(t.Name, tools);
                var actual = t.Actual is { } a ? Degrees(a) : "–";
                var target = t.Target is { } goal && goal > 0 ? Degrees(goal) : null;
                return (object)new
                {
                    name,
                    actual,
                    target = target ?? "off",
                    heating = target is not null,
                    label = target is null ? $"{name}: {actual}, heater off" : $"{name}: {actual}, target {target}",
                };
            })];
    }

    private static string Heater(string name, int tools) => name switch
    {
        "bed" => "Bed",
        "chamber" => "Chamber",
        _ when tools <= 1 => "Hotend",
        _ => "Hotend " + (int.Parse(name.AsSpan(4), CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture),
    };

    internal static string Degrees(double value) => value.ToString("0.#", CultureInfo.InvariantCulture) + " °C";

    /// <summary>A print time in words: <c>2 h 5 min</c>, <c>38 min</c>, <c>45 s</c>.</summary>
    internal static string Duration(int seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours} h {time.Minutes} min"
            : time.TotalMinutes >= 1 ? $"{time.Minutes} min"
            : $"{time.Seconds} s";
    }
}
