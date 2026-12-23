using HomePort.Data;
using HomePort.Web.Mail;
using HomePort.Web.SelfService;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// Password reset links go to an account's other addresses too, so changing them in HomePort is sensitive: whoever
/// calls <see cref="UserIdentityEdits.SetOtherEmailsAsync"/> for an existing account also announces the change to the
/// addresses known before it.
/// </summary>
internal static class OtherEmailChanges
{
    /// <summary>Whether <paramref name="typed"/> adds or removes an address, whatever the order, case or repeats.</summary>
    public static bool Differ(User user, IEnumerable<string> typed)
    {
        HashSet<string> Set(IEnumerable<string> addresses) => addresses
            .Select(a => (IdentityValues.CleanEmail(a) ?? a.Trim()).ToLowerInvariant())
            .Where(a => a.Length > 0 && !string.Equals(a, user.Email, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.Ordinal);
        return !Set(typed).SetEquals(Set(user.OtherEmailList()));
    }

    /// <summary>
    /// Once the current transaction commits, emails <paramref name="known"/> (the account's addresses from before the
    /// change) that the other addresses changed.
    /// </summary>
    public static void Announce(HomePortDb db, MailOutbox outbox, IReadOnlyList<string> known, string username)
    {
        if (known.Count == 0)
        {
            return;
        }

        db.OnCommit(() => outbox.TryQueue((services, ct) => AccountMail.SendAsync(
            services, known, to => SelfServiceEmails.OtherEmailsChanged(to, username), (_, _, _) => Task.CompletedTask, ct)));
    }
}
