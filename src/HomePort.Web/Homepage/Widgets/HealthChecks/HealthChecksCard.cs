using HomePort.Integrations.HealthChecks;

namespace HomePort.Web.Homepage.Widgets.HealthChecks;

/// <summary>The card's JSON and the compat routes' data: display fields only, never a ping or management URL.</summary>
internal static class HealthChecksCard
{
    public const int MaxChecks = 100;

    /// <summary>A tag filter in a request path: at most this long and this many tags.</summary>
    public const int MaxFilterLength = 500;

    /// <summary>The card. A reading that failed for another reason than a refused key is thrown, so the card shows "couldn't be reached" (502).</summary>
    public static object Build(HealthChecksReading reading, HealthChecksSettings settings)
    {
        if (reading.Outcome is UpstreamOutcome.BadAnswer or UpstreamOutcome.Unreachable)
        {
            throw new HttpRequestException("Healthchecks didn't return a readable list of checks.");
        }

        var refused = reading.Outcome == UpstreamOutcome.Refused;
        var checks = reading.Checks.OrderBy(check => Severity(check.Status)).ToList();
        var hidden = checks.Count - MaxChecks;
        return new
        {
            failure = refused ? HomepageCardFailure.Credentials : null,
            problem = refused ? "Healthchecks didn't accept the API key." : null,
            summary = refused ? null : Summary(reading.Checks),
            empty = !refused && checks.Count == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
            checks = checks.Take(MaxChecks).Select(check => Row(check, settings)).ToList(),
        };
    }

    /// <summary>The compat routes' <c>data</c>: the checks with healthchecks.io's own field names, less every URL and key.</summary>
    public static object Compat(IEnumerable<HealthCheck> checks) =>
        checks.Select(check => new Dictionary<string, object?>
        {
            ["name"] = check.Name,
            ["slug"] = check.Slug,
            ["tags"] = string.Join(' ', check.Tags),
            ["desc"] = check.Description,
            ["grace"] = check.GraceSeconds,
            ["n_pings"] = check.Pings,
            ["status"] = check.Status,
            ["started"] = check.Started,
            ["last_ping"] = check.LastPing?.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            ["next_ping"] = check.NextPing?.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
        }).ToList();

    /// <summary>
    /// The tags a <c>/homepage/healthchecks/{tags}</c> request filters by (comma, space or <c>+</c> separated), or null when
    /// there are too many or they're too long. The filter only narrows what the configured call returned; a request never
    /// changes what HomePort asks healthchecks for.
    /// </summary>
    public static IReadOnlyList<string>? FilterTags(string? text)
    {
        if ((text?.Length ?? 0) > MaxFilterLength)
        {
            return null;
        }

        var tags = HealthChecksSettings.SplitTags(text?.Replace('+', ' ')).ToList();
        return tags.Count > HealthChecksSettings.MaxTags ? null : tags;
    }

    /// <summary>The checks that have every one of <paramref name="tags"/>.</summary>
    public static IEnumerable<HealthCheck> WithTags(IEnumerable<HealthCheck> checks, IReadOnlyList<string> tags) =>
        checks.Where(check => tags.All(tag => check.Tags.Contains(tag, StringComparer.Ordinal)));

    private static object Row(HealthCheck check, HealthChecksSettings settings) => new
    {
        name = string.IsNullOrWhiteSpace(check.Name) ? check.Slug : check.Name,
        status = StatusText(check),
        lastPing = check.LastPing?.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
        never = check.LastPing is null,
        desc = settings.ShowDesc && check.Description.Length > 0 ? check.Description : null,
        tags = settings.ShowTags && check.Tags.Count > 0 ? string.Join(' ', check.Tags) : null,
        up = check.Status == "up",
        down = check.Status == "down",
        grace = check.Status == "grace",
        paused = check.Status is "paused" or "new",
    };

    private static string Summary(IReadOnlyList<HealthCheck> checks)
    {
        var parts = new List<string> { $"{checks.Count(c => c.Status == "up")} up", $"{checks.Count(c => c.Status == "down")} down" };
        if (checks.Count(c => c.Status == "grace") is > 0 and var late)
        {
            parts.Add($"{late} late");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>Down first, then late, then the rest; healthchecks' order within each.</summary>
    private static int Severity(string status) => status switch
    {
        "down" => 0,
        "grace" => 1,
        "unknown" => 2,
        "started" => 3,
        "up" => 4,
        "new" => 5,
        _ => 6,
    };

    internal static string StatusText(HealthCheck check) => check.Status switch
    {
        "up" when check.Started => "Up (running)",
        "up" => "Up",
        "down" => "Down",
        "grace" => "Late",
        "paused" => "Paused",
        "new" => "New",
        "started" => "Running",
        _ => "Unknown",
    };
}
