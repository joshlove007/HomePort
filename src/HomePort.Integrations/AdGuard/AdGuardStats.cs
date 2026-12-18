using System.Globalization;
using System.Text.Json;

namespace HomePort.Integrations.AdGuard;

/// <summary>A domain and how often it was asked for (or blocked).</summary>
public sealed record AdGuardDomain(string Domain, long Count);

/// <summary>
/// AdGuard Home's numbers from <c>/control/stats</c> and <c>/control/filtering/status</c>. The query counts are
/// required; the filtering part is null when that call failed. Client addresses (<c>top_clients</c>) are never read.
/// </summary>
public sealed record AdGuardStats(
    long Queries, long BlockedFiltering, long SafeBrowsing, long SafeSearch, long Parental, double AverageProcessingSeconds,
    IReadOnlyList<AdGuardDomain> TopQueried, IReadOnlyList<AdGuardDomain> TopBlocked, bool? FilteringEnabled, long? FilterRules)
{
    public const int MaxDomains = 10;

    public const int MaxDomainLength = 253;

    private const int MaxFilters = 1000;

    /// <summary>Queries blocked by the filter lists (AdGuard Home's "Blocked by filters"), in percent of all queries; 0 when there were none.</summary>
    public double PercentBlocked => Queries > 0 ? Math.Clamp(100.0 * BlockedFiltering / Queries, 0, 100) : 0;

    /// <summary>The numbers, or null when <c>num_dns_queries</c> or <c>num_blocked_filtering</c> is missing or odd.</summary>
    public static AdGuardStats? From(JsonElement stats, JsonElement? filtering)
    {
        if (Count(stats, "num_dns_queries") is not { } queries || Count(stats, "num_blocked_filtering") is not { } blocked)
        {
            return null;
        }

        var (enabled, rules) = Filtering(filtering);
        return new AdGuardStats(
            queries,
            blocked,
            Count(stats, "num_replaced_safebrowsing") ?? 0,
            Count(stats, "num_replaced_safesearch") ?? 0,
            Count(stats, "num_replaced_parental") ?? 0,
            Number(stats, "avg_processing_time") is { } average and >= 0 ? average : 0,
            Domains(stats, "top_queried_domains"),
            Domains(stats, "top_blocked_domains"),
            enabled,
            rules);
    }

    private static (bool? Enabled, long? Rules) Filtering(JsonElement? filtering)
    {
        if (filtering is not { ValueKind: JsonValueKind.Object } status)
        {
            return (null, null);
        }

        bool? enabled = status.TryGetProperty("enabled", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False ? on.GetBoolean() : null;
        if (!status.TryGetProperty("filters", out var filters) || filters.ValueKind != JsonValueKind.Array)
        {
            return (enabled, null);
        }

        var rules = 0L;
        foreach (var filter in filters.EnumerateArray().Take(MaxFilters).Where(f => f.ValueKind == JsonValueKind.Object))
        {
            if (filter.TryGetProperty("enabled", out var active) && active.ValueKind == JsonValueKind.True && Count(filter, "rules_count") is { } count)
            {
                rules = SaturatingSum(rules, count);
            }
        }

        return (enabled, rules);
    }

    /// <summary>AdGuard Home's top lists: an array of one-property objects, <c>{"example.org": 123}</c>.</summary>
    private static List<AdGuardDomain> Domains(JsonElement stats, string name)
    {
        if (!stats.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var domains = new List<AdGuardDomain>();
        foreach (var item in list.EnumerateArray().Take(MaxDomains * 2).Where(i => i.ValueKind == JsonValueKind.Object))
        {
            foreach (var property in item.EnumerateObject().Take(1))
            {
                if (property.Name.Length is > 0 and <= MaxDomainLength && Count(item, property.Name) is { } count)
                {
                    domains.Add(new AdGuardDomain(property.Name, count));
                }
            }

            if (domains.Count == MaxDomains)
            {
                break;
            }
        }

        return domains;
    }

    private static long SaturatingSum(long total, long value) => value > long.MaxValue - total ? long.MaxValue : total + value;

    /// <summary>A whole, non-negative count (as a number or numeric string), capped at <see cref="long.MaxValue"/>.</summary>
    private static long? Count(JsonElement parent, string name) =>
        Number(parent, name) is { } value && value >= 0 ? value >= long.MaxValue ? long.MaxValue : (long)value : null;

    private static double? Number(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
        {
            return null;
        }

        var number = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => double.NaN,
        };
        return double.IsFinite(number) ? number : null;
    }
}
