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
    /// <param name="Resets">The entries of the password and second-step resets it names.</param>
    public sealed record News(string Text, string Key, IReadOnlyList<long> Resets);

    /// <param name="upTo">The entry that made it one; null when none says so.</param>
    public static async Task<News> ReadAsync(HomePortDb db, int id, string? username, DateTime at, long? upTo, CancellationToken cancellationToken)
    {
        var since = at - AdminEmailChanges.Recent;
        var log = db.AuditLog.AsNoTracking().Where(a => a.Time >= since && (upTo == null || a.Id <= upTo));
        var named = string.Create(CultureInfo.InvariantCulture, $"User {id} '");

        var changes = await log
            .Where(a => (a.Action == "user.update" || a.Action == "user.attributes" || a.Action == AdminEmailChanges.Action) &&
                        a.Detail != null && a.Detail.StartsWith(named) && a.Detail.Contains("email"))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time, a.Action, a.UserId, a.Username, Detail = a.Detail! }).ToListAsync(cancellationToken);
        var email = changes.Find(a => a.Action == "user.attributes" ? SyncedEmail(a.UserId, a.Username, a.Detail) : Lists(EmailChange(), a.Detail));
        var hasEmail = email is null || await db.Users.AnyAsync(u => u.Id == id && u.Email != null && u.Email != string.Empty, cancellationToken);

        // SHIP's own link by its user id says who the person is, as in the alert about a link.
        var link = await log
            .Where(a => (a.Action == OidcAccounts.LinkAction && a.UserId == id && (a.Detail == null || !a.Detail.EndsWith(ShipAccountSignIn.ByShipsId))) ||
                        ((a.Action == "user.sso-link" || a.Action == "user.directory-link") && a.Detail != null && a.Detail.StartsWith(named)))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time }).FirstOrDefaultAsync(cancellationToken);

        var passwords = await log
            .Where(a => (a.Action == "user.password-reset" || a.Action == PasswordRecovery.ResetAction || (a.Action == "user.update" && a.Detail!.Contains("password"))) &&
                        a.Detail != null && a.Detail.StartsWith(named))
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time, a.Action, a.UserId, Detail = a.Detail! }).ToListAsync(cancellationToken);
        var password = passwords.Find(a => IsPasswordReset(a.Action, a.UserId, a.Detail, id));

        // A reset names the account only by its id; the entry's own user is the Admin who did it.
        var reset = string.Create(CultureInfo.InvariantCulture, $"two-factor sign-in turned off for user {id}");
        var secondStep = await log.Where(a => a.Action == "user.2fa.reset" && a.Detail == reset)
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time }).FirstOrDefaultAsync(cancellationToken);

        // Only people themselves turn it off (Account > Security, which names nobody else, or the API), so it's told apart.
        var secondStepOff = await log.Where(a => a.Action == "user.2fa.off" && a.UserId == id)
            .OrderByDescending(a => a.Id).Select(a => new { a.Id, a.Time }).FirstOrDefaultAsync(cancellationToken);

        // Said once, with the last of the two.
        var onAgain = (secondStep ?? secondStepOff) is not null && await db.Secrets.AnyAsync(s => s.Name == PasswordSignIn.TotpSecretName(id), cancellationToken) ? ", and it's on again now" : string.Empty;
        var offLast = secondStepOff is not null && (secondStep is null || secondStepOff.Id > secondStep.Id);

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
            (password is null ? string.Empty : $" Its password was {(IsImport(password.Action, password.Detail) ? "set again by an import" : "reset")} on {Day(password.Time)}: check that they know about it.") +
            (secondStep is null ? string.Empty : $" Its two-factor sign-in was reset on {Day(secondStep.Time)}{(offLast ? string.Empty : onAgain)}: check that they know about it.") +
            (secondStepOff is null ? string.Empty : $" They turned off their two-factor sign-in themselves on {Day(secondStepOff.Time)}{(offLast ? onAgain : string.Empty)}: check that it was really them.") +
            (deleted is { } before ? $" Another account with this user name was deleted on {Day(before.Time)}, so this may not be the person you know." : string.Empty),
            string.Create(CultureInfo.InvariantCulture, $"{email?.Id}:{link?.Id}:{deleted?.Id}:{password?.Id}:{secondStep?.Id}:{secondStepOff?.Id}"),
            [.. new[] { password?.Id, secondStep?.Id, secondStepOff?.Id }.OfType<long>()]);
    }

    /// <summary>
    /// Whether an entry about account <paramref name="id"/> says its password was set by somebody else, by a script or through
    /// an emailed link. An account's own <c>user.update</c> (<c>PUT /api/v2/users/{id}</c>) took its current password; an import
    /// never does, whoever runs it.
    /// </summary>
    public static bool IsPasswordReset(string action, int? by, string detail, int id) =>
        action is "user.password-reset" or PasswordRecovery.ResetAction || (action == "user.update" && (by != id || IsImport(action, detail)) && Lists(PasswordSet(), detail));

    /// <summary>
    /// Whether an import changed the account (<c>OrganizrImport</c>). It can't tell whether the password is another one, only
    /// that what's stored for it is different.
    /// </summary>
    public static bool IsImport(string action, string detail) => action == "user.update" && detail.EndsWith(", from Organizr", StringComparison.Ordinal);

    // The ids of the accounts the log knows by this name, for one that was renamed before it was deleted.
    private static async Task<HashSet<string>> HadNameAsync(IQueryable<AuditEntry> log, string username, CancellationToken cancellationToken)
    {
        var name = username.ToLowerInvariant();
        var quoted = $"'{name}'";
#pragma warning disable CA1304, CA1311, CA1862 // Runs in SQL.
        var found = await log.Where(a => (a.UserId != null && a.Username != null && a.Username.ToLower() == name) || (a.Detail != null && a.Detail.StartsWith("User ") && a.Detail.ToLower().Contains(quoted)))
            .Select(a => new { a.UserId, a.Username, a.Action, a.Detail }).ToListAsync(cancellationToken);
#pragma warning restore CA1304, CA1311, CA1862
        HashSet<string> ids = [];
        foreach (var entry in found)
        {
            if (string.Equals(entry.Username, username, StringComparison.OrdinalIgnoreCase) && entry.UserId is { } id)
            {
                ids.Add(id.ToString(CultureInfo.InvariantCulture));
            }

            if (entry.Detail is { } detail && Head().Match(detail) is { Success: true } head &&
                (entry.Action != "user.attributes" || AfterName(entry.UserId, entry.Username, detail) is null) && IsNamed(entry.Action, detail[head.Length..], username))
            {
                ids.Add(head.Groups[1].Value);
            }
        }

        return ids;
    }

    // The whole name: another's can start with this one and a quote.
    private static bool IsNamed(string action, string named, string username)
    {
        if (action == "user.attributes")
        {
            if (ClearSync(named) is not { } clear)
            {
                return named.StartsWith(username + "': ", StringComparison.OrdinalIgnoreCase);
            }

            named = clear;
        }

        return named.LastIndexOf('\'') is >= 0 and var end && named.AsSpan(0, end).Equals(username, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the list of changes in "User 5 'bob': email" has <paramref name="change"/>. A name can hold anything, also text like
    /// this one's, but what HomePort writes after it holds no quote: so the list starts after the last one.
    /// </summary>
    private static bool Lists(Regex change, string detail) => change.IsMatch(detail[(detail.LastIndexOf('\'') + 1)..]);

    /// <summary>Whether SHIP or another sync gave the account another address. Where an entry can be read two ways, one that says so counts.</summary>
    private static bool SyncedEmail(int? account, string? name, string detail) =>
        AfterName(account, name, detail) is { } after ? Fields(after).Any(field => field is "email" or "email removed")
        : ClearSync(detail) is { } clear ? Lists(EmailChange(), clear) : SyncedEmailSomewhere().IsMatch(detail);

    /// <summary>
    /// What a <c>user.attributes</c> entry says after the name. The entry has the account and that name apart too, so whatever the
    /// name holds is no matter. Null for SHIP's from before they had.
    /// </summary>
    private static string? AfterName(int? account, string? name, string detail) =>
        account is { } id && string.Create(CultureInfo.InvariantCulture, $"User {id} '{name}': ") is var head && detail.StartsWith(head, StringComparison.Ordinal) ? detail[head.Length..] : null;

    // "username, email from SHIP; was 'bob'" or "email, as before SHIP": HomePort's own words up to the source.
    private static string[] Fields(string after) =>
        after[..(after.IndexOf(" from ", StringComparison.Ordinal) is >= 0 and var from ? from : after.Length)].Split(", ");

    /// <summary>
    /// An older <c>user.attributes</c> entry of SHIP's when the last quote in it is the name's. Null when nobody can tell, as
    /// one with an old name ends in that, in the same quotes.
    /// </summary>
    private static string? ClearSync(string detail) =>
        detail.EndsWith(" from SHIP", StringComparison.Ordinal) || detail.EndsWith(", as before SHIP", StringComparison.Ordinal) ? detail
        : null;

    private static string Day(DateTime time) => time.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) + " (UTC)";

    // In the list of what changed.
    [GeneratedRegex(@"^: (?:.*, )?email(?: removed)?(?:,|;| from |$)")]
    private static partial Regex EmailChange();

    // The same list after any quote, with nothing in it but names of fields.
    [GeneratedRegex(@"': (?:[^':;,]+, )*email(?: removed)?(?:, [^':;,]+)* from ")]
    private static partial Regex SyncedEmailSomewhere();

    [GeneratedRegex(@"^: (?:.*, )?password(?:,|;|$)")]
    private static partial Regex PasswordSet();

    [GeneratedRegex(@"^User ([0-9]+) '")]
    private static partial Regex Head();

    [GeneratedRegex(@"^User ([0-9]+) '(.*)'$", RegexOptions.Singleline)]
    private static partial Regex Deleted();
}
