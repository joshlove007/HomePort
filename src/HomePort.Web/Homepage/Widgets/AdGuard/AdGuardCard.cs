using System.Globalization;
using HomePort.Integrations.AdGuard;

namespace HomePort.Web.Homepage.Widgets.AdGuard;

/// <summary>The AdGuard Home card's JSON: the counters the settings switch on, the filtering state and, if wanted, the top domains.</summary>
internal static class AdGuardCard
{
    public const int MaxListed = 5;

    public static object Build(AdGuardSettings settings, AdGuardResult? result)
    {
        if (result is null)
        {
            return View(settings, problem: "The AdGuard Home URL isn't a valid http(s) URL.", failure: HomepageCardFailure.Settings);
        }

        if (result.Outcome is AdGuardOutcome.Unreachable or AdGuardOutcome.RequestFailed)
        {
            // The card's usual "couldn't be reached" line (502).
            throw new HttpRequestException("AdGuard Home couldn't be read.");
        }

        if (result is not { Outcome: AdGuardOutcome.Ok, Stats: { } stats })
        {
            return View(settings, problem: AdGuardSource.Describe(result.Outcome),
                failure: result.Outcome == AdGuardOutcome.CredentialsRejected ? HomepageCardFailure.Credentials : HomepageCardFailure.Unavailable);
        }

        var lines = new List<object>();
        if (settings.QueriesToggle)
        {
            lines.Add(new { label = "DNS queries", value = Count(stats.Queries) });
        }

        if (settings.QueriesBlockedToggle)
        {
            lines.Add(new { label = "Blocked by filters", value = Count(stats.BlockedFiltering) });
        }

        if (settings.ProcessingToggle)
        {
            lines.Add(new { label = "Average processing", value = (stats.AverageProcessingSeconds * 1000).ToString("0.##", CultureInfo.InvariantCulture) + " ms" });
        }

        return View(settings, stats, lines);
    }

    private static object View(AdGuardSettings settings, AdGuardStats? stats = null, List<object>? lines = null, string? problem = null, string? failure = null)
    {
        var percent = Math.Round(stats?.PercentBlocked ?? 0, 1);
        return new
        {
            showTitle = settings.HeaderToggle,
            failure,
            problem,
            ok = stats is not null,
            showPercent = stats is not null && settings.PercentToggle,
            percent,
            percentText = percent.ToString("0.0", CultureInfo.InvariantCulture) + "%",
            lines = lines ?? [],
            filtering = stats?.FilteringEnabled switch
            {
                true when stats.FilterRules is { } rules => $"Filtering on · {Count(rules)} rules",
                true => "Filtering on",
                false => "Filtering is off",
                null => null,
            },
            filteringOff = stats?.FilteringEnabled == false,
            showDomains = stats is not null && settings.DomainListToggle,
            // Only sent when the card shows them.
            topBlocked = Domains(settings.DomainListToggle ? stats?.TopBlocked : null),
            topQueried = Domains(settings.DomainListToggle ? stats?.TopQueried : null),
        };
    }

    private static List<object> Domains(IReadOnlyList<AdGuardDomain>? domains) =>
        [.. (domains ?? []).Take(MaxListed).Select(d => new { domain = d.Domain, count = Count(d.Count) })];

    internal static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
