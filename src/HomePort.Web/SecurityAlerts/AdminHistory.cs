using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// What an account that became an Admin or Co-Admin brings along from the last <see cref="AdminEmailChanges.Recent"/>, for
/// its alert. Read from the audit log, so nothing is said about what was cleaned up.
/// </summary>
internal static partial class AdminHistory
{
    /// <summary>Sentences that each start with a space, or nothing.</summary>
    /// <param name="upTo">The entry that made it one; null when none says so.</param>
    public static async Task<string> ReadAsync(HomePortDb db, int id, string? username, DateTime at, long? upTo, CancellationToken cancellationToken)
    {
        var since = at - AdminEmailChanges.Recent;
        var log = db.AuditLog.AsNoTracking().Where(a => a.Time >= since && (upTo == null || a.Id <= upTo));
        var named = string.Create(CultureInfo.InvariantCulture, $"User {id} '");

        var changes = await log
            .Where(a => (a.Action == "user.update" || a.Action == "user.attributes" || a.Action == AdminEmailChanges.Action) &&
                        a.Detail != null && a.Detail.StartsWith(named) && a.Detail.Contains("email"))
            .OrderByDescending(a => a.Id).Select(a => new { a.Time, Detail = a.Detail! }).ToListAsync(cancellationToken);
        var email = changes.Find(a => EmailChange().IsMatch(a.Detail))?.Time;

        // SHIP's own link by its user id says who the person is, as in the alert about a link.
        var link = await log
            .Where(a => (a.Action == OidcAccounts.LinkAction && a.UserId == id && (a.Detail == null || !a.Detail.EndsWith(ShipAccountSignIn.ByShipsId))) ||
                        ((a.Action == "user.sso-link" || a.Action == "user.directory-link") && a.Detail != null && a.Detail.StartsWith(named)))
            .OrderByDescending(a => a.Id).Select(a => (DateTime?)a.Time).FirstOrDefaultAsync(cancellationToken);

        DateTime? deleted = null;
        if (username is not null)
        {
            var gone = await log.Where(a => (a.Action == "user.delete" || a.Action == LocalAccount.DeletedAction) && a.Detail != null)
                .OrderByDescending(a => a.Id).Select(a => new { a.Time, Detail = a.Detail! }).ToListAsync(cancellationToken);
            deleted = gone.Find(a => string.Equals(Deleted().Match(a.Detail).Groups[1].Value, username, StringComparison.OrdinalIgnoreCase))?.Time;
        }

        return (email is { } changed ? $" Its email address was changed on {Day(changed)}: check that the one it has now is theirs." : string.Empty) +
               (link is { } linked ? $" A sign-in was linked to it on {Day(linked)}: check that it's theirs too." : string.Empty) +
               (deleted is { } before ? $" Another account with this user name was deleted on {Day(before)}, so this may not be the person you know." : string.Empty);
    }

    private static string Day(DateTime time) => time.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) + " (UTC)";

    // In the list of what changed after the name, which may end in "from Keycloak; was 'bob'".
    [GeneratedRegex(@"': (?:[^']*, )?email(?:,|;| from |$)")]
    private static partial Regex EmailChange();

    [GeneratedRegex(@"^User [0-9]+ '(.*)'$", RegexOptions.Singleline)]
    private static partial Regex Deleted();
}
