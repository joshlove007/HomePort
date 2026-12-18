using System.Globalization;
using System.Text.Json;

namespace HomePort.Integrations.Pihole;

/// <summary>A domain and how often it was asked for (or blocked).</summary>
public sealed record PiholeDomain(string Domain, long Count);

/// <summary>
/// One Pi-hole's numbers from <c>/api/stats/summary</c> (and <c>/api/stats/top_domains?blocked=true</c>). Only the
/// query counts are required; the rest is null when the Pi-hole didn't send it.
/// </summary>
public sealed record PiholeStats(
    long Total, long Blocked, double PercentBlocked, long? UniqueDomains, long? ActiveClients, long? DomainsOnBlocklist,
    long? GravityUpdated, IReadOnlyList<PiholeDomain> TopBlocked)
{
    public const int MaxDomainLength = 253;

    /// <summary>The summary's numbers, or null when <c>queries.total</c> or <c>queries.blocked</c> is missing or odd.</summary>
    public static PiholeStats? From(JsonElement summary, JsonElement? topBlocked, int maxTop)
    {
        if (!summary.TryGetProperty("queries", out var queries) || queries.ValueKind != JsonValueKind.Object ||
            Count(queries, "total") is not { } total || Count(queries, "blocked") is not { } blocked)
        {
            return null;
        }

        var percent = Number(queries, "percent_blocked") is { } reported and >= 0 and <= 100 ? reported : Percent(blocked, total);
        return new PiholeStats(
            total,
            blocked,
            percent,
            Count(queries, "unique_domains"),
            Child(summary, "clients") is { } clients ? Count(clients, "active") : null,
            Child(summary, "gravity") is { } gravity ? Count(gravity, "domains_being_blocked") : null,
            Child(summary, "gravity") is { } updated ? Count(updated, "last_update") : null,
            Domains(topBlocked, maxTop));
    }

    /// <summary>Blocked share of all queries in percent, 0 when there were none.</summary>
    public static double Percent(long blocked, long total) => total > 0 ? Math.Clamp(100.0 * blocked / total, 0, 100) : 0;

    private static IReadOnlyList<PiholeDomain> Domains(JsonElement? top, int max)
    {
        if (top is not { ValueKind: JsonValueKind.Object } body || !body.TryGetProperty("domains", out var domains) || domains.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. domains.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => (Name: item.TryGetProperty("domain", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null, Count: Count(item, "count")))
            .Where(item => item.Name is { Length: > 0 and <= MaxDomainLength } && item.Count is not null)
            .Take(max)
            .Select(item => new PiholeDomain(item.Name!, item.Count!.Value))];
    }

    private static JsonElement? Child(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Object ? child : null;

    /// <summary>A whole, non-negative count (as a number or numeric string), capped at <see cref="long.MaxValue"/>.</summary>
    internal static long? Count(JsonElement parent, string name) =>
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
