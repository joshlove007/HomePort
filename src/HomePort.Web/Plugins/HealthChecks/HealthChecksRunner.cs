using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.HealthChecks;

/// <summary>What a run did: null <see cref="Problem"/> when it ran.</summary>
internal sealed record HealthChecksRun(string? Problem, IReadOnlyList<HealthCheckResult> Results)
{
    public const string Busy = "A run is going on already";

    public bool Ran => Problem is null;
}

/// <summary>
/// One run of the HealthChecks plugin: each enabled service's addresses are requested (GET, headers only, 10 seconds
/// each, no redirects followed, through <see cref="PluginNetwork"/>'s rules: never loopback, link-local or cloud
/// metadata addresses), and the service's check at the ping server gets <c>&lt;ping URL&gt;/&lt;uuid&gt;</c> when all
/// answered, <c>&lt;ping URL&gt;/&lt;uuid&gt;/fail</c> otherwise (healthchecks.io's documented ping API). Any answer
/// below 400 is up, and 401 or 403 when the settings say so. Results are stored, the newest
/// <see cref="KeepPerCheck"/> per check. Neither addresses nor errors are logged (an address can hold a token).
/// </summary>
internal sealed partial class HealthChecksRunner(PluginHttp http, HomePortDb db, PluginRuns runs, TimeProvider time, ILogger<HealthChecksRunner> logger)
{
    public const string RunName = "healthchecks";
    public const int KeepPerCheck = 100;
    public const int Parallel = 4;

    internal static TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public async Task<HealthChecksRun> RunAsync(CancellationToken cancellationToken)
    {
        using var run = runs.TryStart(RunName);
        if (run is null)
        {
            return new HealthChecksRun(HealthChecksRun.Busy, []);
        }

        var settings = await HealthChecksPluginSettings.ReadAsync(new SettingsStore(db, time), cancellationToken);
        if (!settings.Enabled)
        {
            return new HealthChecksRun("The HealthChecks plugin is off", []);
        }

        if (!PluginNetwork.IsUsableUrl(settings.PingUrl, out var pingBase))
        {
            return new HealthChecksRun("The ping URL isn't an http:// or https:// address", []);
        }

        var items = HealthCheckItem.Parse(settings.Items).Where(item => item.Runs).ToList();
        var results = new HealthCheckResult[items.Count];
        await System.Threading.Tasks.Parallel.ForEachAsync(Enumerable.Range(0, items.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = cancellationToken },
            async (index, token) => results[index] = await CheckAsync(items[index], settings, pingBase, token));

        db.HealthCheckResults.AddRange(results);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var uuid in results.Select(r => r.Uuid).Distinct(StringComparer.Ordinal))
        {
            var cutoff = await db.HealthCheckResults.Where(r => r.Uuid == uuid).OrderByDescending(r => r.Id)
                .Skip(KeepPerCheck).Select(r => (long?)r.Id).FirstOrDefaultAsync(cancellationToken);
            if (cutoff is { } last)
            {
                await db.HealthCheckResults.Where(r => r.Uuid == uuid && r.Id <= last).ExecuteDeleteAsync(cancellationToken);
            }
        }

        return new HealthChecksRun(null, results);
    }

    /// <summary>Deletes results older than a month, counted from <paramref name="from"/>: checks that are no longer configured fade out.</summary>
    internal static async Task<int> PruneAsync(HomePortDb db, TimeProvider time, DateTime from, CancellationToken cancellationToken)
    {
        var keep = TimeSpan.FromDays(30);
        var cutoff = from - keep;
        var undatedUpTo = await UndatedEntries.UpToAsync(db, time, "healthchecks", db.HealthCheckResults.Where(r => r.Time < UndatedEntries.First).Select(r => r.Id), from, keep, cancellationToken);
        return await db.HealthCheckResults.Where(r => r.Time < cutoff && (r.Time >= UndatedEntries.First || r.Id <= undatedUpTo)).ExecuteDeleteAsync(cancellationToken);
    }

    private async Task<HealthCheckResult> CheckAsync(HealthCheckItem item, HealthChecksPluginSettings settings, Uri pingBase, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var (up, detail) = (true, string.Empty);
        foreach (var url in item.Urls())
        {
            (up, detail) = await ProbeAsync(new Uri(url), settings, cancellationToken);
            if (!up)
            {
                break;
            }
        }

        var duration = (int)Math.Min(Stopwatch.GetElapsedTime(started).TotalMilliseconds, int.MaxValue);
        var ping = new Uri(pingBase.AbsoluteUri.TrimEnd('/') + "/" + item.Uuid + (up ? string.Empty : "/fail"));
        return new HealthCheckResult
        {
            Time = time.GetUtcNow().UtcDateTime,
            Uuid = item.Uuid,
            Name = item.Name.Length > 100 ? item.Name[..100] : item.Name,
            Up = up,
            Detail = detail,
            Pinged = await PingAsync(ping, cancellationToken),
            DurationMs = duration,
        };
    }

    /// <summary>Whether the service is up, and what was seen in words.</summary>
    internal async Task<(bool Up, string Detail)> ProbeAsync(Uri url, HealthChecksPluginSettings settings, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            var up = status < 400 || (status == 401 && settings.UnauthorizedIsUp) || (status == 403 && settings.ForbiddenIsUp);
            return (up, string.Create(CultureInfo.InvariantCulture, $"HTTP {status}"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, string.Create(CultureInfo.InvariantCulture, $"No answer within {ProbeTimeout.TotalSeconds:0} seconds"));
        }
        catch (HttpRequestException exception)
        {
            return (false, Describe(exception));
        }
    }

    private async Task<bool> PingAsync(Uri ping, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ping);
            using var response = await http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The type only: the ping URL carries the check's id.
            LogPingFailed(logger, exception.GetType().Name);
            return false;
        }
    }

    internal static string Describe(HttpRequestException exception) =>
        PluginNetwork.IsBlockedAddress(exception) ? "Address not allowed (loopback, link-local or cloud metadata)"
        : exception.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "Unknown host name",
            HttpRequestError.SecureConnectionError => "TLS or certificate problem",
            HttpRequestError.ConnectionError => "Couldn't connect",
            _ => "No usable answer",
        };

    [LoggerMessage(EventId = 5300, Level = LogLevel.Warning, Message = "HealthChecks ping failed ({Error})")]
    private static partial void LogPingFailed(ILogger logger, string error);
}
