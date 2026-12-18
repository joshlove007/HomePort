using System.Globalization;
using HomePort.Data;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin.Audit;

/// <summary>
/// What the audit page and its CSV export show. <see cref="From"/> and <see cref="To"/> are whole UTC days, both
/// included. Create it with <see cref="Create"/> or <see cref="FromQuery"/>, which trim and cap the text fields.
/// </summary>
internal sealed record AuditFilter(DateOnly? From, DateOnly? To, string? User, string? ActionPrefix, AuditResult Result)
{
    public const int PageSize = 50;

    private const int MaxText = 100;

    public static AuditFilter None { get; } = new(null, null, null, null, AuditResult.Any);

    public static AuditFilter Create(DateOnly? from, DateOnly? to, string? user, string? actionPrefix, AuditResult result) =>
        new(from, to, Text(user), Text(actionPrefix), result);

    /// <summary>Reads <c>?from=2026-12-01&amp;to=2026-12-18&amp;user=bob&amp;action=signin.&amp;result=failure</c>.</summary>
    public static AuditFilter FromQuery(IQueryCollection query) => Create(
        Date(query["from"]),
        Date(query["to"]),
        query["user"],
        query["action"],
        Enum.TryParse<AuditResult>(query["result"], ignoreCase: true, out var result) && Enum.IsDefined(result) ? result : AuditResult.Any);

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
        if (From is { } from)
        {
            var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            entries = entries.Where(a => a.Time >= start);
        }

        // The last representable day has no next day to stop before, and nothing lies beyond it anyway.
        if (To is { } to && to != DateOnly.MaxValue)
        {
            var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            entries = entries.Where(a => a.Time < end);
        }

        if (User is { } name)
        {
            // The name recorded at the time (deleted accounts included), plus the current account with that name, so its
            // entries from before a rename show too.
            var userId = await db.Users.Where(u => u.Username == name).Select(u => (int?)u.Id).FirstOrDefaultAsync(cancellationToken);
            entries = userId is { } id
                ? entries.Where(a => a.UserId == id || EF.Functions.Collate(a.Username!, "NOCASE") == name)
                : entries.Where(a => EF.Functions.Collate(a.Username!, "NOCASE") == name);
        }

        if (ActionPrefix is { } prefix)
        {
            // A range instead of StartsWith: SQLite can use the (Action, Time) index for it, not for LIKE.
            var after = string.Concat(prefix.AsSpan(0, prefix.Length - 1), char.ToString((char)(prefix[^1] + 1)));
            entries = entries.Where(a => string.Compare(a.Action, prefix) >= 0 && string.Compare(a.Action, after) < 0);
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

    private static string? Text(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > MaxText ? trimmed[..MaxText] : trimmed;
    }

    private static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
}
