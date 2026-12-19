using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.OctoPrint;

/// <summary>A heater's reading: <c>tool0</c>, <c>tool1</c>..., <c>bed</c> or <c>chamber</c>, in °C.</summary>
public sealed record OctoPrintTemperature(string Name, double? Actual, double? Target);

/// <summary>OctoPrint's state flags (<c>/api/printer</c>), the ones the card uses.</summary>
public sealed record OctoPrintFlags(bool Operational, bool Printing, bool Paused, bool Pausing, bool Cancelling, bool Error, bool Ready);

/// <summary>
/// What OctoPrint said: the job call's status, and for a readable answer the job (state text, file, progress, times in
/// seconds) and, while a printer is connected, its flags and temperatures. <see cref="Printer"/> is null when OctoPrint
/// has no printer connected (it answers 409), which is a state to show, not a failure.
/// </summary>
public sealed record OctoPrintStatus(
    HttpStatusCode Status,
    bool Readable,
    string? State = null,
    string? File = null,
    long? FileSize = null,
    double? Completion = null,
    int? PrintTime = null,
    int? PrintTimeLeft = null,
    int? EstimatedPrintTime = null,
    OctoPrintFlags? Printer = null,
    IReadOnlyList<OctoPrintTemperature>? Temperatures = null);

/// <summary>
/// OctoPrint's REST API, from its public documentation: <c>GET api/job</c> (the current job and its progress) and
/// <c>GET api/printer?exclude=sd</c> (state flags and temperatures; 409 while no printer is connected). The API key
/// goes in the <c>X-Api-Key</c> header. Only the job's file name, progress, times, the state and the temperatures leave
/// this class (not who started the print, nor the file's path).
/// </summary>
public sealed partial class OctoPrintClient(HttpClient http)
{
    public const int MaxResponseBytes = 1024 * 1024;

    public const int MaxHeaters = 16;

    public async Task<OctoPrintStatus> GetStatusAsync(string apiKey, CancellationToken cancellationToken)
    {
        var job = GetAsync("api/job", apiKey, cancellationToken);
        var printer = GetAsync("api/printer?exclude=sd", apiKey, cancellationToken);
        await Task.WhenAll(job, printer);

        var (status, body) = job.Result;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || printer.Result.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new OctoPrintStatus(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? status : printer.Result.Status, false);
        }

        if (body is not { ValueKind: JsonValueKind.Object } answer || JsonFields.Text(answer, "state", 100) is not { } state)
        {
            return new OctoPrintStatus(status, false);
        }

        var details = JsonFields.Get(answer, "job") ?? default;
        var file = JsonFields.Get(details, "file") ?? default;
        var progress = JsonFields.Get(answer, "progress") ?? default;
        // Only 409 means "no printer connected"; any other failure, or a printer answer without its state flags, fails the reading.
        OctoPrintFlags? flags = null;
        List<OctoPrintTemperature>? temperatures = null;
        if (printer.Result.Status != HttpStatusCode.Conflict)
        {
            if (printer.Result.Body is not { ValueKind: JsonValueKind.Object } printerBody || Printer(printerBody) is not ({ } readFlags, var readTemperatures))
            {
                return new OctoPrintStatus(printer.Result.Status, false);
            }

            (flags, temperatures) = (readFlags, readTemperatures);
        }

        return new OctoPrintStatus(
            status,
            true,
            state,
            JsonFields.Text(file, "display", 200) ?? JsonFields.Text(file, "name", 200),
            JsonFields.Long(file, "size") is >= 0 and var size ? size : null,
            JsonFields.Number(progress, "completion") is { } completion ? Math.Clamp(completion, 0, 100) : null,
            Seconds(progress, "printTime"),
            Seconds(progress, "printTimeLeft"),
            Seconds(details, "estimatedPrintTime"),
            flags,
            temperatures);
    }

    /// <summary>An API key that can go in a header: printable ASCII, no spaces.</summary>
    public static bool IsUsableKey(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && apiKey.Length <= 512 && apiKey.All(c => c is > ' ' and < (char)127);

    private static int? Seconds(JsonElement element, string name) => JsonFields.Int(element, name) is >= 0 and var seconds ? seconds : null;

    private static (OctoPrintFlags?, List<OctoPrintTemperature>?) Printer(JsonElement printer)
    {
        var flags = JsonFields.Get(JsonFields.Get(printer, "state") ?? default, "flags") is { ValueKind: JsonValueKind.Object } f
            ? new OctoPrintFlags(
                JsonFields.Bool(f, "operational") ?? false,
                JsonFields.Bool(f, "printing") ?? false,
                JsonFields.Bool(f, "paused") ?? false,
                JsonFields.Bool(f, "pausing") ?? false,
                JsonFields.Bool(f, "cancelling") ?? false,
                (JsonFields.Bool(f, "error") ?? false) || ((JsonFields.Bool(f, "closedOrError") ?? false) && !(JsonFields.Bool(f, "operational") ?? false)),
                JsonFields.Bool(f, "ready") ?? false)
            : null;

        var temperatures = new List<OctoPrintTemperature>();
        if (JsonFields.Get(printer, "temperature") is { ValueKind: JsonValueKind.Object } readings)
        {
            foreach (var heater in readings.EnumerateObject())
            {
                if (heater.Value.ValueKind == JsonValueKind.Object && Heater().IsMatch(heater.Name) && temperatures.Count < MaxHeaters)
                {
                    temperatures.Add(new OctoPrintTemperature(heater.Name, JsonFields.Number(heater.Value, "actual"), JsonFields.Number(heater.Value, "target")));
                }
            }
        }

        return (flags, temperatures);
    }

    private async Task<(HttpStatusCode Status, JsonElement? Body)> GetAsync(string pathAndQuery, string apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(pathAndQuery, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return (answer.Status, JsonFields.Parse(answer.Body));
    }

    [GeneratedRegex("^(tool[0-9]{1,2}|bed|chamber)$", RegexOptions.CultureInvariant)]
    private static partial Regex Heater();
}
