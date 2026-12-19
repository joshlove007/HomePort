using System.Globalization;
using System.Linq.Expressions;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Admin.Audit;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin.Audit;

/// <summary>
/// What the audit page and its CSV export show. <see cref="From"/> and <see cref="To"/> are whole days, both included,
/// in <see cref="Zone"/> (the viewer's time zone as their browser names it; UTC when empty). <see cref="Areas"/> are
/// <see cref="AuditText.Areas"/> prefixes joined by commas, in that list's order; an entry in any of them matches.
/// Create it with <see cref="Create"/> or <see cref="FromQuery"/>, which trim and cap the text fields.
/// </summary>
internal sealed record AuditFilter(DateOnly? From, DateOnly? To, string? User, string? ActionPrefix, AuditResult Result, string? Zone = null, string? Areas = null)
{
    public const int PageSize = 50;

    private const int MaxText = 100;

    public static AuditFilter None { get; } = new(null, null, null, null, AuditResult.Any);

    public static AuditFilter Create(DateOnly? from, DateOnly? to, string? user, string? actionPrefix, AuditResult result,
        string? zone = null, IEnumerable<string>? areas = null) =>
        new(from, to, Text(user), Text(actionPrefix), result, Text(zone), AreaList(areas));

    /// <summary>Reads <c>?from=2026-12-01&amp;to=2026-12-18&amp;tz=Europe/London&amp;area=signin.&amp;area=user.&amp;user=bob&amp;action=signin.&amp;result=failure</c>.</summary>
    public static AuditFilter FromQuery(IQueryCollection query) => Create(
        Date(query["from"]),
        Date(query["to"]),
        query["user"],
        query["action"],
        Enum.TryParse<AuditResult>(query["result"], ignoreCase: true, out var result) && Enum.IsDefined(result) ? result : AuditResult.Any,
        query["tz"],
        query["area"].OfType<string>());

    /// <summary>The area prefixes picked, in <see cref="AuditText.Areas"/> order.</summary>
    public IReadOnlyList<string> AreaPrefixes => Areas?.Split(',') ?? [];

    /// <summary>The query string <see cref="FromQuery"/> reads back, starting with <c>?</c> (empty when nothing is set).</summary>
    public string ToQueryString()
    {
        var query = new QueryBuilder();
        if (From is { } from)
        {
            query.Add("from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (To is { } to)
        {
            query.Add("to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (Zone is { } zone)
        {
            query.Add("tz", zone);
        }

        foreach (var area in AreaPrefixes)
        {
            query.Add("area", area);
        }

        if (User is { } user)
        {
            query.Add("user", user);
        }

        if (ActionPrefix is { } action)
        {
            query.Add("action", action);
        }

        if (Result != AuditResult.Any)
        {
            query.Add("result", Result.ToString().ToLowerInvariant());
        }

        return query.ToString();
    }

    /// <summary>The matching entries, newest first.</summary>
    public async Task<IQueryable<AuditEntry>> ApplyAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        IQueryable<AuditEntry> entries = db.AuditLog.AsNoTracking();
        var zone = BrowserTimeZone.Find(Zone).Zone;
        if (From is { } from)
        {
            var start = StartOfDay(from, zone);
            entries = entries.Where(a => a.Time >= start);
        }

        // The last representable day has no next day to stop before, and nothing lies beyond it anyway.
        if (To is { } to && to != DateOnly.MaxValue)
        {
            var end = StartOfDay(to.AddDays(1), zone);
            entries = entries.Where(a => a.Time < end);
        }

        if (User is { } name)
        {
            // The name recorded at the time (deleted accounts included), plus the current account with that name, so its
            // entries from before a rename show too. Username is NOCASE in the database, so case doesn't matter.
            var userId = await db.Users.Where(u => u.Username == name).Select(u => (int?)u.Id).FirstOrDefaultAsync(cancellationToken);
            entries = userId is { } id
                ? entries.Where(a => a.UserId == id || a.Username == name)
                : entries.Where(a => a.Username == name);
        }

        if (AreaPrefixes.Count > 0)
        {
            entries = entries.Where(StartsWithAny(AreaPrefixes));
        }

        if (ActionPrefix is { } prefix)
        {
            entries = entries.Where(StartsWithAny([prefix]));
        }

        entries = Result switch
        {
            AuditResult.Success => entries.Where(AuditOutcomes.IsSuccess),
            AuditResult.Failure => entries.Where(AuditOutcomes.IsFailure),
            _ => entries,
        };

        return entries.OrderByDescending(a => a.Time).ThenByDescending(a => a.Id);
    }

    /// <summary>One page (from 1) of <see cref="PageSize"/> entries and the total number that match.</summary>
    public async Task<(List<AuditEntry> Rows, int Total)> PageAsync(HomePortDb db, int page, CancellationToken cancellationToken)
    {
        var entries = await ApplyAsync(db, cancellationToken);
        var total = await entries.CountAsync(cancellationToken);
        var rows = await entries.Skip((Math.Max(page, 1) - 1) * PageSize).Take(PageSize).ToListAsync(cancellationToken);
        return (rows, total);
    }

    /// <summary>
    /// When <paramref name="day"/> starts in <paramref name="zone"/>, in UTC. Where the clocks go forward at midnight the
    /// day starts at the first minute that exists; where they go back, at the first of the two midnights.
    /// </summary>
    internal static DateTime StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(15);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        // The first and last days of the calendar can start before 0001-01-01 or after 9999-12-31 in UTC: clamp.
        var ticks = Math.Clamp(local.Ticks - offset.Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    // a => (a.Action >= "signin." && a.Action < "signin/") || ...: ranges instead of StartsWith, since SQLite can use the
    // (Action, Time) index for them, not for LIKE.
    private static Expression<Func<AuditEntry, bool>> StartsWithAny(IEnumerable<string> prefixes)
    {
        var entry = Expression.Parameter(typeof(AuditEntry), "a");
        var action = Expression.Property(entry, nameof(AuditEntry.Action));
        var compare = typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;
        var zero = Expression.Constant(0);
        var body = prefixes
            .Select(prefix => (Expression)Expression.AndAlso(
                Expression.GreaterThanOrEqual(Expression.Call(compare, action, Expression.Constant(prefix)), zero),
                Expression.LessThan(Expression.Call(compare, action, Expression.Constant(After(prefix))), zero)))
            .Aggregate(Expression.OrElse);
        return Expression.Lambda<Func<AuditEntry, bool>>(body, entry);
    }

    private static string After(string prefix) => string.Concat(prefix.AsSpan(0, prefix.Length - 1), char.ToString((char)(prefix[^1] + 1)));

    // Only known areas, each once, in the page's order; nothing picked is null, so filters compare by value.
    private static string? AreaList(IEnumerable<string>? areas)
    {
        var picked = areas?.Select(area => area.Trim()).ToHashSet(StringComparer.Ordinal) ?? [];
        var known = AuditText.Areas.Select(area => area.Prefix).Where(picked.Contains).ToList();
        return known.Count == 0 ? null : string.Join(',', known);
    }

    private static string? Text(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > MaxText ? trimmed[..MaxText] : trimmed;
    }

    private static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
}