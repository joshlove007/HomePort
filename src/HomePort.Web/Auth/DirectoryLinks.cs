using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>Keeps directory (LDAP) links pointing at the configured directory, and makes them when an admin says so.</summary>
internal static class DirectoryLinks
{
    /// <summary>
    /// After an Admin changes the directory settings so that its issuer changed (other servers, port, scheme or base
    /// DN), moves every directory link to <paramref name="newIssuer"/>: the admin vouches that it's the same directory.
    /// Links under <paramref name="oldIssuer"/> (the directory in use until now) go first; a name already linked in the
    /// new directory keeps that link and the older one stays where it was. Saves; returns how many moved.
    /// </summary>
    public static async Task<int> MoveToIssuerAsync(HomePortDb db, string oldIssuer, string newIssuer, DateTime now, CancellationToken cancellationToken) =>
        oldIssuer == newIssuer ? 0 : (await MoveAsync(db, oldIssuer, newIssuer, _ => true, now, cancellationToken)).Moved;

    /// <summary>
    /// The same after a repair, when what was stored couldn't be read, so nobody vouched for a change of directory. Each link still
    /// says which directory made it: only those of the same one move (<see cref="IsSameDirectory"/>). Returns how many were left too.
    /// </summary>
    public static Task<(int Moved, int Left)> MoveToRepairedAsync(HomePortDb db, string newIssuer, DateTime now, CancellationToken cancellationToken) =>
        MoveAsync(db, newIssuer, newIssuer, issuer => IsSameDirectory(issuer, newIssuer), now, cancellationToken);

    /// <summary>
    /// Whether <paramref name="newIssuer"/> is the directory of <paramref name="oldIssuer"/> under another port, with other TLS or with
    /// fewer of its servers. Another server or base DN may be another directory, where the same names are other people.
    /// </summary>
    internal static bool IsSameDirectory(string oldIssuer, string newIssuer)
    {
        var (before, after) = (Parts(oldIssuer), Parts(newIssuer));
        return after.Hosts.Length > 0 && after.Hosts.All(host => before.Hosts.Contains(host, StringComparer.Ordinal)) && before.BaseDn == after.BaseDn;

        // As DirectoryIdentity.Issuer writes it: ldaps://dc1.example.com,dc2.example.com:636/dc=example,dc=com
        static (string[] Hosts, string BaseDn) Parts(string issuer)
        {
            var address = issuer[(issuer.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0 ? scheme + 3 : 0)..];
            var slash = address.IndexOf('/', StringComparison.Ordinal);
            var port = slash < 0 ? -1 : address.LastIndexOf(':', slash);
            return port < 0 ? ([], string.Empty) : (address[..port].Split(',', StringSplitOptions.RemoveEmptyEntries), address[(slash + 1)..]);
        }
    }

    private static async Task<(int Moved, int Left)> MoveAsync(
        HomePortDb db, string oldIssuer, string newIssuer, Func<string, bool> moves, DateTime now, CancellationToken cancellationToken)
    {
        var taken = (await db.ExternalLogins
                .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == newIssuer)
                .Select(l => l.Subject)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var moving = await db.ExternalLogins
            .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer != newIssuer)
            .ToListAsync(cancellationToken);

        var moved = 0;
        foreach (var link in moving.Where(l => moves(l.Issuer)).OrderBy(l => l.Issuer == oldIssuer ? 0 : 1).ThenByDescending(l => l.Linked))
        {
            if (taken.Add(link.Subject))
            {
                link.Issuer = newIssuer;
                link.Linked = now;
                moved++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return (moved, moving.Count(l => !taken.Contains(l.Subject)));
    }

    /// <summary>
    /// Makes <paramref name="user"/> a directory account linked to the directory <paramref name="ldap"/> describes under
    /// its own user name: what sign-in checks before the directory may reach an Admin or Co-Admin (docs/spec/auth-and-sso.md
    /// §9 item 11), and what the importer writes. An admin vouches for it. The account's one directory link moves here if
    /// it had one elsewhere. Returns why not, or null; saves.
    /// </summary>
    public static async Task<string?> LinkAsync(HomePortDb db, LdapSettings ldap, User user, DateTime now, CancellationToken cancellationToken)
    {
        if (user.IsLocalAccount)
        {
            return LocalAccount.NoOtherSignIn;
        }

        if (await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
        {
            return ShipDirectory.ShipMode.OnlyShip;
        }

        if (!ldap.IsConfigured)
        {
            return "Directory sign-in isn't set up: add the LDAP servers in the sign-in settings first.";
        }

        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var subject = PasswordSignIn.DirectorySubject(DirectoryIdentity.NormalizeName(user.Username));
        var holder = await db.ExternalLogins.FirstOrDefaultAsync(
            l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer && l.Subject == subject, cancellationToken);
        if (holder is not null && holder.UserId != user.Id)
        {
            return $"Another account (id {holder.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture)}) already signs in with the directory name '{subject}'.";
        }

        if (holder is null)
        {
            await DirectoryPasswordCopy.ClassifyBeforeLinkAsync(db, user, cancellationToken);
            if (await db.ExternalLogins.FirstOrDefaultAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken) is { } previous)
            {
                previous.Issuer = issuer;
                previous.Subject = subject;
                previous.Linked = now;
            }
            else
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = issuer, Subject = subject, UserId = user.Id, Linked = now });
            }
        }

        user.AuthSource = DirectoryIdentity.Provider;
        user.DirectorySignInDisabled = false;
        // A new way into the account: whatever was pending for it (a two-factor challenge) starts over.
        user.RotateSecurityStamp();
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }
}
