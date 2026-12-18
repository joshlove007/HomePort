using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.Requests;

/// <summary>Checks the request widgets' settings pages share.</summary>
internal static class RequestAdmin
{
    public const int MaxRefreshMs = HomepageRules.MaxRefreshSeconds * 1000;

    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The list options: a known group (or anyone signed in), a season choice, a list size and a refresh interval.</summary>
    public static async Task<AdminError?> ValidateAsync(HomePortDb db, int requestGroupId, string? tvDefault, int limit, int refreshMs, CancellationToken cancellationToken)
    {
        if (tvDefault?.Trim().ToLowerInvariant() is not ("all" or "first" or "last"))
        {
            return AdminError.Invalid("TV default");
        }

        if (limit is < 1 or > RequestOptions.MaxLimit)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"List 1 to {RequestOptions.MaxLimit} requests.");
        }

        if (refreshMs is not 0 and (< HomepageCards.MinRefreshMs or > MaxRefreshMs))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");
        }

        return requestGroupId == GroupLevels.AnySignedIn || await db.Groups.AnyAsync(g => g.Id == requestGroupId, cancellationToken)
            ? null
            : AdminError.Invalid("Group");
    }

    /// <summary>A deadline for a settings page's test, so a stalled app never keeps the page busy.</summary>
    public static CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TestTimeout);
        return deadline;
    }
}
