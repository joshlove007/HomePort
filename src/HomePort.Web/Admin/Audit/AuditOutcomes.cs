using System.Linq.Expressions;
using HomePort.Data;

namespace HomePort.Web.Admin.Audit;

internal enum AuditResult
{
    Any,
    Success,
    Failure,
}

/// <summary>
/// Entries have no result column; an action that records a refusal or a failure ends in one of
/// <see cref="FailureEndings"/> (for example <c>signin.failed</c>, <c>signin.directory-refused</c>). See docs/development.md.
/// </summary>
internal static class AuditOutcomes
{
    public static IReadOnlyList<string> FailureEndings { get; } = ["failed", "refused", "denied", "rejected", "collision", "unreadable", "error", "blocked"];

    /// <summary>For database queries. SQLite's LIKE ignores ASCII case, so this matches <see cref="Failed"/>.</summary>
    public static Expression<Func<AuditEntry, bool>> IsFailure { get; } = BuildIsFailure();

    public static Expression<Func<AuditEntry, bool>> IsSuccess { get; } =
        Expression.Lambda<Func<AuditEntry, bool>>(Expression.Not(IsFailure.Body), IsFailure.Parameters);

    public static bool Failed(string action) => FailureEndings.Any(ending => action.EndsWith(ending, StringComparison.OrdinalIgnoreCase));

    // a => a.Action.EndsWith("failed") || a.Action.EndsWith("refused") || ..., which EF turns into LIKE '%failed' OR ...
    private static Expression<Func<AuditEntry, bool>> BuildIsFailure()
    {
        var entry = Expression.Parameter(typeof(AuditEntry), "a");
        var action = Expression.Property(entry, nameof(AuditEntry.Action));
        var endsWith = typeof(string).GetMethod(nameof(string.EndsWith), [typeof(string)])!;
        var body = FailureEndings
            .Select(ending => (Expression)Expression.Call(action, endsWith, Expression.Constant(ending)))
            .Aggregate(Expression.OrElse);
        return Expression.Lambda<Func<AuditEntry, bool>>(body, entry);
    }
}
