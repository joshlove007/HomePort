using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.Monitorr;

/// <summary>A service tile from Monitorr. <see cref="Status"/> is <c>online</c>, <c>offline</c> or <c>unresponsive</c>.</summary>
public sealed record MonitorrService(string Name, string Status, string? Link, int? PingMs);

/// <summary>What Monitorr answered: the status, and the services when it was a readable 2xx service list.</summary>
public sealed record MonitorrAnswer(HttpStatusCode Status, IReadOnlyList<MonitorrService>? Services);

/// <summary>
/// Monitorr's service loop, <c>GET assets/php/loop.php</c> (Monitorr's own page polls it; see the project's public
/// source): an HTML fragment with one <c>&lt;div class="col-lg-4"&gt;</c> tile per enabled service, holding the title in a
/// <c>servicetitle</c> (or <c>servicetitlenolink</c>, <c>servicetitleoffline</c>) element, a status button
/// (<c>btnonline</c> "Online", <c>btnoffline</c> "Offline", <c>btnunknown</c> "Unresponsive"), the service's link on
/// <c>a.servicetile</c> when it has one, and a ping time in a <c>pingcircle</c>'s title when pings are on. Monitorr runs
/// its checks while it answers, so the call can take a while. Only names, statuses, http(s) links and ping times leave
/// this class; the fragment itself (with its scripts) never does.
/// </summary>
public sealed partial class MonitorrClient(HttpClient http)
{
    public const string LoopPath = "assets/php/loop.php";

    public const int MaxResponseBytes = 2 * 1024 * 1024;

    public const int MaxServices = 500;

    /// <summary>Monitorr ends every loop answer with this log line, even when no service is enabled.</summary>
    internal const string LoopMarker = "Service check complete";

    /// <summary>
    /// The services. Throws <see cref="HttpRequestException"/> when Monitorr can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't finish answering in time; an answer that isn't
    /// Monitorr's service loop has no services.
    /// </summary>
    public async Task<MonitorrAnswer> GetServicesAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LoopPath);
        request.Headers.Accept.ParseAdd("text/html");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new MonitorrAnswer(answer.Status, answer.Body is null ? null : Parse(Encoding.UTF8.GetString(answer.Body)));
    }

    /// <summary>The services in a loop answer, in Monitorr's order; null when the page isn't one.</summary>
    internal static List<MonitorrService>? Parse(string html)
    {
        var services = new List<MonitorrService>();
        foreach (var tile in html.Split("<div class=\"col-lg-4\">", StringSplitOptions.None).Skip(1))
        {
            if (services.Count >= MaxServices)
            {
                break;
            }

            if (StatusOf(tile) is not { } status)
            {
                continue;
            }

            var title = Title().Match(tile);
            var name = title.Success ? WebUtility.HtmlDecode(title.Groups["name"].Value).Trim() : string.Empty;
            services.Add(new MonitorrService(
                name.Length > 200 ? name[..200] : name,
                status,
                Link().Match(tile) is { Success: true } link ? SafeLink(WebUtility.HtmlDecode(link.Groups["href"].Value)) : null,
                Ping().Match(tile) is { Success: true } ping && int.TryParse(ping.Groups["ms"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? ms : null));
        }

        return services.Count > 0 || html.Contains(LoopMarker, StringComparison.Ordinal) ? services : null;
    }

    private static string? StatusOf(string tile) => StatusButton().Match(tile) is { Success: true } button
        ? button.Groups["status"].Value switch
        {
            "online" => "online",
            "offline" => "offline",
            _ => "unresponsive",
        }
        : null;

    /// <summary>The service's own link, when it's an absolute http(s) URL without a user name or password in it.</summary>
    internal static string? SafeLink(string href) =>
        href.Length <= 2000 && Uri.TryCreate(href.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.AbsoluteUri
            : null;

    [GeneratedRegex(""""class="btn(?<status>online|offline|unknown)"""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StatusButton();

    [GeneratedRegex("""id="servicetitle(?:nolink|offline)?"[^>]*>\s*<div>(?<name>[^<]{0,1000})</div>""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Title();

    [GeneratedRegex(""""<a class="servicetile" href="(?<href>[^"]{0,4000})"""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Link();

    [GeneratedRegex(""""title="Ping response time: (?<ms>\d{1,7}) ms"""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Ping();
}
