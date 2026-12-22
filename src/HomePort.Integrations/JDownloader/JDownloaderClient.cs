using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.JDownloader;

/// <summary>
/// JDownloader through a MyJD-API bridge (rix1337's myjd-api, a small service that signs in to My.JDownloader for its
/// callers): <c>GET</c> of the bridge's address, with HTTP basic authentication when the bridge has a login, answers
/// <c>{"downloader_state", "grabber_collecting", "update_ready", "packages": {"downloader", "linkgrabber_decrypted",
/// "linkgrabber_offline", "linkgrabber_failed"}}</c>, each list an array of packages or <c>false</c>. Sizes, speeds and
/// times come preformatted (<c>"1.5 GB"</c>, <c>"2.0 MB/s"</c>, <c>"1h:2m:3s"</c>). The bridge is treated as
/// untrusted: the answer is read within <see cref="MaxResponseBytes"/>, at most <see cref="MaxPackages"/> per list,
/// every field is checked for its type and text is cut short. Links, file names, URLs and paths are never passed on.
/// Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed partial class JDownloaderClient(HttpClient http)
{
    public const string App = "jdownloader";

    public const int MaxResponseBytes = 4 * 1024 * 1024;

    public const int MaxPackages = 1000;

    private const int MaxText = 500;

    private const int MaxShortText = 40;

    private const int MaxHosts = 20;

    private const int MaxDepth = 16;

    /// <summary>The bridge's lists, in the order the card shows them, with what an entry of each is doing.</summary>
    public static readonly IReadOnlyList<(string List, DownloadKind Kind, string State)> Lists =
    [
        ("downloader", DownloadKind.Downloading, "Downloading"),
        ("linkgrabber_decrypted", DownloadKind.Queued, "In LinkGrabber"),
        ("linkgrabber_offline", DownloadKind.Error, "Offline"),
        ("linkgrabber_failed", DownloadKind.Error, "Failed"),
    ];

    /// <summary>
    /// The packages, from the bridge's full address <paramref name="endpoint"/> (<see cref="JDownloaderSettings.Endpoint"/>,
    /// as typed: <c>/api/myjd</c> and <c>/api/myjd/</c> can be different routes). The bridge checks its login on every
    /// call, so every call goes through <see cref="DownloaderSessions.CheckedAsync"/>.
    /// </summary>
    public Task<DownloaderSnapshot> LoadAsync(
        DownloaderSessions sessions, string key, string? username, string? password, Uri endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(endpoint);
        var auth = DownloaderHttp.Basic(username, password);
        return sessions.CheckedAsync(App, key, token => ReadAsync(auth, endpoint, token), cancellationToken);
    }

    private async Task<DownloaderSnapshot> ReadAsync(AuthenticationHeaderValue? auth, Uri endpoint, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = auth;
        request.Headers.Accept.ParseAdd("application/json");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        if (answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return DownloaderSnapshot.Refused;
        }

        if (!answer.IsSuccess || answer.Body is null ||
            DownloaderHttp.ParseJson(answer.Body, MaxDepth) is not JsonObject info || info["packages"] is not JsonObject packages)
        {
            return DownloaderSnapshot.Failed;
        }

        var state = DownloaderHttp.Text(info, "downloader_state").Trim().ToUpperInvariant();
        var items = new List<DownloadItem>();
        foreach (var (list, kind, label) in Lists)
        {
            if (packages[list] is JsonArray entries)
            {
                items.AddRange(entries.OfType<JsonObject>().Take(MaxPackages).Select(package => Item(package, list, kind, label, state)));
            }
        }

        return new DownloaderSnapshot(
            DownloaderOutcome.Ok,
            items,
            DownloadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.DownloadSpeed)),
            Paused: state == "PAUSE",
            Status: [Short(DownloaderHttp.Text(info, "downloader_state"), MaxShortText), Flag(info["grabber_collecting"]), Flag(info["update_ready"])]);
    }

    /// <summary>A true or false the bridge sent, else null.</summary>
    private static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    internal static DownloadItem Item(JsonObject package, string list, DownloadKind listKind, string listState, string downloaderState)
    {
        var name = Short(DownloaderHttp.Text(package, "name"), MaxText);
        var percent = Math.Clamp(DownloaderHttp.Number(package, "percentage"), 0, 100);
        var enabled = package["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || on;
        var speed = Rate(package["speed"]);
        var (kind, state) = list != "downloader" ? (listKind, listState)
            : percent >= 100 ? (DownloadKind.Done, "Finished")
            : !enabled ? (DownloadKind.Paused, "Disabled")
            : downloaderState == "PAUSE" ? (DownloadKind.Paused, "Paused")
            : downloaderState != "RUNNING" ? (DownloadKind.Paused, "Stopped")
            : speed > 0 ? (DownloadKind.Downloading, "Downloading")
            : (DownloadKind.Queued, "Waiting");
        var upstream = new JsonObject
        {
            ["list"] = list,
            ["name"] = name,
            ["links"] = DownloaderHttp.RawNumber(package["links"]),
            ["enabled"] = enabled,
            ["hosts"] = package["hosts"] is JsonArray hosts
                ? new JsonArray([.. hosts.OfType<JsonValue>().Select(host => host.TryGetValue<string>(out var text) ? text : null)
                    .OfType<string>().Take(MaxHosts).Select(host => (JsonNode)Short(host, MaxShortText))])
                : null,
            ["size"] = Short(DownloaderHttp.Text(package, "size"), MaxShortText),
            ["done"] = Short(DownloaderHttp.Text(package, "done"), MaxShortText),
            ["percentage"] = percent,
            ["speed"] = Short(DownloaderHttp.Text(package, "speed"), MaxShortText),
            ["eta"] = Short(DownloaderHttp.Text(package, "eta"), MaxShortText),
            // As the bridge wrote it: a JavaScript-sized id must not turn into a nearby double (or infinity).
            ["uuid"] = package["uuid"] is JsonValue uuid && uuid.TryGetValue<string>(out var id) ? Short(id, MaxShortText) : DownloaderHttp.RawNumber(package["uuid"]),
        };
        var eta = Duration(DownloaderHttp.Text(package, "eta"));
        return new DownloadItem(
            upstream,
            name,
            kind,
            state,
            percent / 100,
            kind == DownloadKind.Downloading ? speed : 0,
            0,
            EtaSeconds: kind == DownloadKind.Downloading && eta > 0 ? eta : null,
            Size: Bytes(DownloaderHttp.Text(package, "size")),
            Ratio: null,
            Category: string.Empty);
    }

    /// <summary>A preformatted size such as <c>1.5 GB</c> (binary units) in bytes; 0 when it isn't one.</summary>
    internal static long Bytes(string text)
    {
        var match = SizePattern().Match(text.Length <= MaxShortText ? text : string.Empty);
        if (!match.Success || !double.TryParse(match.Groups["n"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
        {
            return 0;
        }

        var power = "_KMGTP".IndexOf(match.Groups["unit"].Value is { Length: 1 } unit ? char.ToUpperInvariant(unit[0]) : '_', StringComparison.Ordinal);
        return DownloaderHttp.Clamp(number * Math.Pow(1024, Math.Max(power, 0)));
    }

    /// <summary>A preformatted time such as <c>1d:2h:3m:4.5s</c> in seconds; 0 when it isn't one.</summary>
    internal static long Duration(string text)
    {
        if (text.Length is 0 or > MaxShortText)
        {
            return 0;
        }

        var seconds = 0.0;
        foreach (var part in text.Split(':'))
        {
            var match = DurationPartPattern().Match(part.Trim());
            if (!match.Success || !double.TryParse(match.Groups["n"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
            {
                return 0;
            }

            seconds += number * match.Groups["unit"].Value switch { "d" => 86_400, "h" => 3_600, "m" => 60, _ => 1 };
        }

        return DownloaderHttp.Clamp(Math.Round(seconds));
    }

    /// <summary>A speed: the bridge's <c>"2.0 MB/s"</c>, or a plain number of bytes per second.</summary>
    private static long Rate(JsonNode? speed) => speed switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) && text.EndsWith("/s", StringComparison.Ordinal) => Bytes(text[..^2]),
        JsonValue value when value.TryGetValue<double>(out var number) && double.IsFinite(number) => DownloaderHttp.Clamp(number),
        _ => 0,
    };

    private static string Short(string text, int max) => text.Length > max ? text[..max] : text;

    [GeneratedRegex(@"^\s*(?<n>\d{1,15}(?:\.\d{1,6})?)\s*(?<unit>[KMGTP]?)B?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SizePattern();

    [GeneratedRegex(@"^(?<n>\d{1,9}(?:\.\d{1,6})?)(?<unit>[dhms])$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DurationPartPattern();
}
