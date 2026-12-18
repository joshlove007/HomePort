using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>Keeps directory (LDAP) links pointing at the configured directory.</summary>
internal static class DirectoryLinks
{
    /// <summary>
    /// After an Admin changes the directory settings so that its issuer changed (other servers, port, scheme or base
    /// DN), moves every directory link to <paramref name="newIssuer"/>: the admin vouches that it's the same directory.
    /// Links under <paramref name="oldIssuer"/> (the directory in use until now) go first; a name already linked in the
    /// new directory keeps that link and the older one stays where it was. Saves; returns how many moved.
    /// </summary>
    public static async Task<int> MoveToIssuerAsync(HomePortDb db, string oldIssuer, string newIssuer, DateTime now, CancellationToken cancellationToken)
    {
        if (oldIssuer == newIssuer)
        {
            return 0;
        }

        var taken = (await db.ExternalLogins
                .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == newIssuer)
                .Select(l => l.Subject)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var moving = await db.ExternalLogins
            .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer != newIssuer)
            .ToListAsync(cancellationToken);

        var moved = 0;
        foreach (var link in moving.OrderBy(l => l.Issuer == oldIssuer ? 0 : 1).ThenByDescending(l => l.Linked))
        {
            if (taken.Add(link.Subject))
            {
                link.Issuer = newIssuer;
                link.Linked = now;
                moved++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return moved;
    }
}
