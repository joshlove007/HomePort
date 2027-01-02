using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// What an account that became an Admin or Co-Admin brings along from the last <see cref="AdminEmailChanges.Recent"/>, for
/// its alert. Read from the audit log, so nothing is said about what was cleaned up.
/// </summary>
internal static partial class AdminHistory
{
    /// <param name="Text">Sentences that each start with a space, or nothing.</param>
    /// <param name="Key">Which entries it's from: the same while there's nothing new to say.</param>
    public sealed record News(string Text, string Key);

    /// <param name="upTo">The entry that made it one; null when none says so.</param>
    public static async Task<News> ReadAsync(HomePortDb db, int id, string? username, DateTime at, long? upTo, CancellationToken cancellationToken)
    {
        var since = at - AdminEmailChanges.Recent;
        var log = db.AuditLog.AsNoTracking().Where(a => a.Time >= since && (upTo == null || a.Id <= upTo));
        var named = string.Create(CultureInfo.InvariantCulture, $"User {id} '");

        var changes = await log
            .Where(a => (a.Action == "user.update" || a.Action == "user.attributes" || a.Action == AdminEmailChanges.Action) &&
                        a.Detail != null && a.Detail.StartsWith(named) && a.Detail.Contains("email"))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time, Detail = a.Detail! }).ToListAsync(cancellationToken);
        var email = changes.Find(a => Names(EmailChange(), a.Detail));
        var hasEmail = email is null || await db.Users.AnyAsync(u => u.Id == id && u.Email != null && u.Email != string.Empty, cancellationToken);

        // SHIP's own link by its user id says who the person is, as in the alert about a link.
        var link = await log
            .Where(a => (a.Action == OidcAccounts.LinkAction && a.UserId == id && (a.Detail == null || !a.Detail.EndsWith(ShipAccountSignIn.ByShipsId))) ||
                        ((a.Action == "user.sso-link" || a.Action == "user.directory-link") && a.Detail != null && a.Detail.StartsWith(named)))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time }).FirstOrDefaultAsync(cancellationToken);

        // Somebody else's, or through an emailed link. What people change themselves with their own password isn't a reset.
        var passwords = await log
            .Where(a => (a.Action == "user.password-reset" || a.Action == PasswordRecovery.ResetAction || (a.Action == "user.update" && a.Detail!.Contains("password"))) &&
                        a.Detail != null && a.Detail.StartsWith(named))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time, a.Action, Detail = a.Detail! }).ToListAsync(cancellationToken);
        var password = passwords.Find(a => a.Action != "user.update" || Names(PasswordSet(), a.Detail));

        // A reset names the account only by its id; the entry's own user is the Admin who did it.
        var reset = string.Create(CultureInfo.InvariantCulture, $"two-factor sign-in turned off for user {id}");
        var secondStep = await log
            .Where(a => (a.Action == "user.2fa.reset" && a.Detail == reset) || (a.Action == "user.2fa.off" && a.Detail != null && a.Detail.StartsWith(named)))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time }).FirstOrDefaultAsync(cancellationToken);

        (long Id, DateTime Time)? deleted = null;
        if (username is not null)
        {
            var gone = await log.Where(a => (a.Action == "user.delete" || a.Action == LocalAccount.DeletedAction) && a.Detail != null)
                .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time, Detail = a.Detail! }).ToListAsync(cancellationToken);
            var had = gone.Count == 0 ? [] : await HadNameAsync(log, username, cancellationToken);
            deleted = gone.Select(a => (a.Id, a.Time, Match: Deleted().Match(a.Detail)))
                .Where(a => string.Equals(a.Match.Groups[2].Value, username, StringComparison.OrdinalIgnoreCase) || had.Contains(a.Match.Groups[1].Value))
                .Select(a => ((long, DateTime)?)(a.Id, a.Time)).FirstOrDefault();
        }

        return new(
            (email is null ? string.Empty : $" Its email address was changed on {Day(email.Time)}{(hasEmail ? ": check that the one it has now is theirs" : ", and it has none now")}.") +
            (link is null ? string.Empty : $" A sign-in was linked to it on {Day(link.Time)}: check that it's theirs too.") +
            (password is null ? string.Empty : $" Its password was reset on {Day(password.Time)}: check that they know about it.") +
            (secondStep is null ? string.Empty : $" Its two-factor sign-in was turned off on {Day(secondStep.Time)}: check that they know about it.") +
            (deleted is { } before ? $" Another account with this user name was deleted on {Day(before.Time)}, so this may not be the person you know." : string.Empty),
            string.Create(CultureInfo.InvariantCulture, $"{email?.Id}:{link?.Id}:{deleted?.Id}:{password?.Id}:{secondStep?.Id}"));
    }

    // The ids of the accounts the log knows by this name, for one that was renamed before it was deleted.
    private static async Task<HashSet<string>> HadNameAsync(IQueryable<AuditEntry> log, string username, CancellationToken cancellationToken)
    {
        var name = username.ToLowerInvariant();
        var quoted = $"'{name}'";
#pragma warning disable CA1304, CA1311, CA1862 // Runs in SQL.
        var found = await log.Where(a => (a.UserId != null && a.Username != null && a.Username.ToLower() == name) || (a.Detail != null && a.Detail.StartsWith("User ") && a.Detail.ToLower().Contains(quoted)))
            .Select(a => new { a.UserId, a.Username, a.Detail }).ToListAsync(cancellationToken);
#pragma warning restore CA1304, CA1311, CA1862
        HashSet<string> ids = [];
        foreach (var entry in found)
        {
            if (string.Equals(entry.Username, username, StringComparison.OrdinalIgnoreCase) && entry.UserId is { } id)
            {
                ids.Add(id.ToString(CultureInfo.InvariantCulture));
            }

            if (Head().Match(entry.Detail ?? string.Empty) is { Success: true } head && string.Compare(entry.Detail, head.Length, quoted, 0, quoted.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                ids.Add(head.Groups[1].Value);
            }
        }

        return ids;
    }

    // HomePort's own text follows the name and holds no quote, so it starts at the last one. SHIP's entry may go on with the
    // old name ("; was 'bob'"): both names can hold anything, so every place where that could begin is looked at.
    private static bool Names(Regex change, string detail)
    {
        if (change.IsMatch(AfterName(detail)))
        {
            return true;
        }

        for (var was = detail.IndexOf(Was, StringComparison.Ordinal); detail.EndsWith('\'') && was >= 0; was = detail.IndexOf(Was, was + 1, StringComparison.Ordinal))
        {
            if (change.IsMatch(AfterName(detail[..was])))
            {
                return true;
            }
        }

        return false;

        static string AfterName(string text) => text[(text.LastIndexOf('\'') + 1)..];
    }

    private const string Was = "; was '";

    private static string Day(DateTime time) => time.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) + " (UTC)";

    // In the list of what changed.
    [GeneratedRegex(@"^: (?:.*, )?email(?: removed)?(?:,|;| from |$)")]
    private static partial Regex EmailChange();

    [GeneratedRegex(@"^: (?:.*, )?password(?:,|;|$)")]
    private static partial Regex PasswordSet();

    [GeneratedRegex(@"^User ([0-9]+) ")]
    private static partial Regex Head();

    [GeneratedRegex(@"^User ([0-9]+) '(.*)'$", RegexOptions.Singleline)]
    private static partial Regex Deleted();
}
