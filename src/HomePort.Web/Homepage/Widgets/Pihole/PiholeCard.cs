using System.Globalization;
using HomePort.Integrations.Pihole;

namespace HomePort.Web.Homepage.Widgets.Pihole;

/// <summary>The Pi-hole card's JSON: per Pi-hole (or all combined) the counters as label and value, and the most blocked domains.</summary>
internal static class PiholeCard
{
    public static object Build(PiholeSettings settings, IReadOnlyList<PiholeServerResult>? results)
    {
        if (results is null)
        {
            return View(settings, [], "Enter each Pi-hole's http(s) address, at most four, separated by commas.", HomepageCardFailure.Settings);
        }

        var ok = results.Where(r => r.Result is { Outcome: PiholeOutcome.Ok, Stats: not null }).ToList();
        var failed = results.Where(r => r.Result.Outcome != PiholeOutcome.Ok).ToList();
        if (ok.Count == 0 && failed.All(r => r.Result.Outcome is PiholeOutcome.Unreachable or PiholeOutcome.RequestFailed))
        {
            // Nothing to show and nothing the admin can fix in HomePort: the card's usual "couldn't be reached" line (502).
            throw new HttpRequestException("No Pi-hole could be read.");
        }

        var problem = failed.Count == 0 ? null
            : string.Join(" ", failed.Select(r => results.Count > 1 ? $"{r.Name}: {PiholeSource.Describe(r.Result.Outcome)}" : PiholeSource.Describe(r.Result.Outcome)));
        List<object> blocks = settings.Combine && ok.Count > 1
            ? [Combined(ok.Select(r => r.Result.Stats!).ToList())]
            : ok.Select(r => Block(results.Count > 1 ? r.Name : null, r.Result.Stats!)).ToList();
        // Nothing to show is a failure of the whole card; one Pi-hole of several is a note under the others.
        var failure = ok.Count > 0 ? null
            : failed.Any(r => r.Result.Outcome == PiholeOutcome.CredentialsRejected) ? HomepageCardFailure.Credentials
            : HomepageCardFailure.Unavailable;
        return View(settings, blocks, problem, failure);
    }

    private static object View(PiholeSettings settings, List<object> blocks, string? problem, string? failure = null) => new
    {
        showTitle = settings.HeaderToggle,
        failure,
        problem,
        blocks,
    };

    private static object Block(string? name, PiholeStats stats)
    {
        var lines = new List<object>
        {
            Line("Total queries", Count(stats.Total)),
            Line("Blocked", Count(stats.Blocked)),
        };
        if (stats.DomainsOnBlocklist is { } domains)
        {
            lines.Add(Line("Domains on blocklists", Count(domains)));
        }

        if (stats.ActiveClients is { } clients)
        {
            lines.Add(Line("Active clients", Count(clients)));
        }

        return Shape(name, stats.PercentBlocked, lines, stats.TopBlocked);
    }

    /// <summary>All Pi-holes as one: queries and blocked add up, the top lists merge.</summary>
    private static object Combined(List<PiholeStats> all)
    {
        var total = Sum(all.Select(s => s.Total));
        var blocked = Sum(all.Select(s => s.Blocked));
        var top = all.SelectMany(s => s.TopBlocked)
            .GroupBy(d => d.Domain, StringComparer.OrdinalIgnoreCase)
            .Select(g => new PiholeDomain(g.Key, Sum(g.Select(d => d.Count))))
            .OrderByDescending(d => d.Count).ThenBy(d => d.Domain, StringComparer.Ordinal)
            .Take(PiholeConnections.TopBlockedCount)
            .ToList();
        List<object> lines = [Line("Total queries", Count(total)), Line("Blocked", Count(blocked)), Line("Pi-holes", Count(all.Count))];
        return Shape($"{all.Count} Pi-holes", PiholeStats.Percent(blocked, total), lines, top);
    }

    private static object Shape(string? name, double percent, List<object> lines, IReadOnlyList<PiholeDomain> top) => new
    {
        name,
        percent = Math.Round(percent, 1),
        percentText = Math.Round(percent, 1).ToString("0.0", CultureInfo.InvariantCulture) + "%",
        lines,
        top = top.Select(d => new { domain = d.Domain, count = Count(d.Count) }).ToList(),
    };

    private static object Line(string label, string value) => new { label, value };

    internal static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    internal static long Sum(IEnumerable<long> values)
    {
        var total = 0L;
        foreach (var value in values)
        {
            total = value > long.MaxValue - total ? long.MaxValue : total + value;
        }

        return total;
    }
}
