using System.Data;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Signing in with SHIP while HomePort follows it. The objectGUID in SHIP's token decides which account it is, never a
/// name, an address or a group in the token. SHIP is read first, so a new person gets in at once.
/// </summary>
internal static class ShipAccountSignIn
{
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    // Longer than SHIP needs. When it takes longer still, the last good copy decides.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>The account of the person SHIP signed in, linked to this identity. Throws when they can't sign in.</summary>
    public static async Task<User> FindAsync(
        IServiceProvider services, HomePortDb db, string providerId, OidcIdentity identity, DateTime now, CancellationToken cancellationToken)
    {
        await CheckProviderAsync(services, db, providerId, cancellationToken);
        var id = IdOf(identity);
        try
        {
            // Not cancelled with the request: others may be waiting for the same answer.
            await services.GetRequiredService<ShipSync>().ReadAsync(Fresh, CancellationToken.None).WaitAsync(Patience, cancellationToken);
        }
        catch (TimeoutException)
        {
        }

        await FollowAsync(services, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var person = await db.ShipPeople.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken)
            ?? throw new OidcSignInException("SHIP hasn't told HomePort about you yet. Try again in a minute, or ask an admin.");
        if (person.RemovedReason is not null || !person.Enabled)
        {
            throw new OidcSignInException("SHIP gives you no access to HomePort. Ask an admin.");
        }

        if (person.Locked)
        {
            throw new OidcSignInException("Your account is locked in SHIP. Try again when that has ended, or ask an admin.");
        }

        var link = await db.ExternalLogins.FirstOrDefaultAsync(l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);
        var user = await FindByIdAsync(db, providerId, identity, id, cancellationToken)
            ?? throw new OidcSignInException("You have no HomePort account. Ask an admin to put you in one of the groups in SHIP that HomePort uses.");
        await db.Entry(user).ReloadAsync(cancellationToken);
        if (user.IsLocalAccount)
        {
            throw new OidcSignInException(LocalAccount.NoOtherSignIn);
        }

        if (user.Disabled)
        {
            throw new OidcSignInException("This account is disabled.");
        }

        if (user.Locked)
        {
            throw new OidcSignInException("This account is locked. Ask an admin to unlock it.");
        }

        if (link is null)
        {
            await LinkAsync(db, user, providerId, identity, now, cancellationToken);
        }
        else
        {
            link.IdentifiersVouched = identity.IdentifiersVouched;
        }

        user.LastLogin = now;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return user;
    }

    // The copy can be newer than the accounts: HomePort stopped in between, or changing them failed. Nobody gets in with a
    // level they no longer have.
    private static async Task FollowAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            await ShipFollower.FollowAsync(services.GetRequiredService<IServiceScopeFactory>(), services.GetRequiredService<TimeProvider>(), cancellationToken);
        }
        catch (ShipFeedException)
        {
            // A level that can't be given at the moment changes nobody's access. The admin page says so.
        }
        catch (Exception exception) when (exception is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            throw new OidcSignInException("HomePort couldn't bring your account up to date with SHIP. Try again in a minute, or ask an admin.");
        }
    }

    /// <summary>
    /// Before a signed-in person links their account by hand: only to SHIP, and never to somebody whose account is another
    /// one, or an account that is somebody else's.
    /// </summary>
    public static async Task CheckLinkAsync(
        IServiceProvider services, HomePortDb db, string providerId, OidcIdentity identity, int userId, CancellationToken cancellationToken)
    {
        await CheckProviderAsync(services, db, providerId, cancellationToken);
        var id = IdOf(identity);
        if ((await FindByIdAsync(db, providerId, identity, id, cancellationToken) is { } theirs && theirs.Id != userId) ||
            await IsSomebodyElseAsync(db, providerId, identity.Issuer, userId, id, cancellationToken))
        {
            throw new OidcSignInException("Following SHIP, HomePort knows this account and this SHIP sign-in as two different people, so it doesn't link them.");
        }
    }

    private static async Task CheckProviderAsync(IServiceProvider services, HomePortDb db, string providerId, CancellationToken cancellationToken)
    {
        if (await ShipMode.ProviderIdAsync(db, services.GetRequiredService<SettingsStore>(), cancellationToken) != providerId)
        {
            throw new OidcSignInException("HomePort takes its people from SHIP, so sign in with SHIP.");
        }
    }

    private static Guid IdOf(OidcIdentity identity) => Guid.TryParse(identity.Subject, out var id)
        ? id
        : throw new OidcSignInException("SHIP didn't say who you are in a way HomePort understands. Update SHIP.");

    /// <summary>
    /// The one account tied to this person by an id, the same ids <see cref="ShipPlanner"/> goes by. A link from an old
    /// address of SHIP counts: the id is the directory's, not the address's. Null when there is none. Throws when it isn't
    /// clear whose account it is: neither of two people may get into what could be the other's.
    /// </summary>
    private static async Task<User?> FindByIdAsync(HomePortDb db, string providerId, OidcIdentity identity, Guid id, CancellationToken cancellationToken)
    {
        var (subject, text) = (identity.Subject, id.ToString("D"));
        var users = await db.Users
            .Where(u => !u.IsLocalAccount && (u.DirectoryObjectId == id || db.ShipAccounts.Any(a => a.UserId == u.Id && a.ShipId == id) ||
                db.ExternalLogins.Any(l => l.UserId == u.Id && (l.Issuer == identity.Issuer || l.Provider == providerId || l.Provider == OidcPresets.Ship) &&
                                           (l.Subject == subject || l.Subject == text))))
            .Take(2)
            .ToListAsync(cancellationToken);
        if (users.Count > 1)
        {
            throw new OidcSignInException("More than one HomePort account is tied to you in SHIP. Ask an admin to sort that out.");
        }

        return users.Count == 0 ? null
            : await IsSomebodyElseAsync(db, providerId, identity.Issuer, users[0].Id, id, cancellationToken)
                ? throw new OidcSignInException("Your HomePort account is also tied to somebody else in SHIP. Ask an admin to sort that out.")
                : users[0];
    }

    /// <summary>
    /// Whether account <paramref name="userId"/> is tied to a person other than <paramref name="id"/>. An id nobody in SHIP
    /// has says nothing (an old address, another directory), except in a link SHIP made at today's address.
    /// </summary>
    private static async Task<bool> IsSomebodyElseAsync(HomePortDb db, string providerId, string issuer, int userId, Guid id, CancellationToken cancellationToken)
    {
        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == userId && (l.Issuer == issuer || l.Provider == providerId || l.Provider == OidcPresets.Ship))
            .ToListAsync(cancellationToken);
        if (links.Any(l => l.Issuer == issuer && !(Guid.TryParse(l.Subject, out var linked) && linked == id)))
        {
            return true;
        }

        var others = links.Select(l => Guid.TryParse(l.Subject, out var linked) ? linked : id)
            .Append(await db.Users.Where(u => u.Id == userId).Select(u => u.DirectoryObjectId).SingleAsync(cancellationToken) ?? id)
            .Append(await db.ShipAccounts.Where(a => a.UserId == userId).Select(a => a.ShipId).SingleOrDefaultAsync(cancellationToken) ?? id)
            .Where(other => other != id)
            .Distinct()
            .ToList();
        return others.Count > 0 && await db.ShipPeople.AnyAsync(p => others.Contains(p.Id) && p.RemovedReason != ShipReasons.Missing, cancellationToken);
    }

    private static async Task LinkAsync(HomePortDb db, User user, string providerId, OidcIdentity identity, DateTime now, CancellationToken cancellationToken)
    {
        // One link for each provider. An old one here is from another address of SHIP, or the same id written differently.
        if (await db.ExternalLogins.FirstOrDefaultAsync(l => l.UserId == user.Id && l.Provider == providerId, cancellationToken) is { } old)
        {
            db.ExternalLogins.Remove(old);
            await db.SaveChangesAsync(cancellationToken);
        }

        db.ExternalLogins.Add(new ExternalLogin
        {
            Provider = providerId,
            Issuer = identity.Issuer,
            Subject = identity.Subject,
            UserId = user.Id,
            Linked = now,
            IdentifiersVouched = identity.IdentifiersVouched,
        });
        db.AuditLog.Add(new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = "oidc.link", Detail = $"Linked {providerId} by the id SHIP has for them" });
    }
}
