using System.Data;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Signing in with SHIP while HomePort follows it. The objectGUID in SHIP's token decides which account it is, never a
/// name, an address or a group in the token. SHIP is read first, so a new person gets in at once.
/// </summary>
internal static partial class ShipAccountSignIn
{
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    // Longer than SHIP needs. When it takes longer still, the last good copy decides.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>The account of the person SHIP signed in, linked to this identity. Throws when they can't sign in, or the provider no longer has the <paramref name="connection"/> that answered.</summary>
    public static async Task<User> FindAsync(
        IServiceProvider services, HomePortDb db, string providerId, string connection, OidcIdentity identity, DateTime now, CancellationToken cancellationToken)
    {
        await CheckProviderAsync(db, providerId, identity.Issuer, cancellationToken);
        var id = IdOf(identity);
        try
        {
            // Not cancelled with the request: others may be waiting for the same answer.
            await services.GetRequiredService<ShipSync>().ReadAsync(Fresh, CancellationToken.None).WaitAsync(Patience, cancellationToken);
        }
        catch (TimeoutException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // Whatever is wrong with the answer or with saving it: who may sign in is what the last good copy says.
            LogReadFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ShipAccountSignIn)), exception);
        }

        await FollowAsync(services, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await OidcConnection.CheckAsync(db, providerId, connection, cancellationToken);
        var person = await db.ShipPeople.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken)
            ?? throw new OidcSignInException(!await db.ShipPeople.AnyAsync(cancellationToken)
                ? $"HomePort couldn't read SHIP's people yet, so nobody can sign in with SHIP right now. An admin can get in with the Local account at {LocalAccount.SignInPath}."
                : "SHIP hasn't told HomePort about you yet. Try again in a minute, or ask an admin.");
        if (person.RemovedReason is not null || !person.Enabled)
        {
            throw new OidcSignInException("SHIP gives you no access to HomePort. Ask an admin.");
        }

        if (person.Locked)
        {
            throw new OidcSignInException("Your account is locked in SHIP. Try again when that has ended, or ask an admin.");
        }

        var link = await db.ExternalLogins.FirstOrDefaultAsync(l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);
        var (userId, problem) = (await ShipTies.LoadAsync(db, cancellationToken)).AccountOf(id);
        if (problem is not null)
        {
            throw new OidcSignInException(problem);
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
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
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogFollowFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ShipAccountSignIn)), exception);
            throw new OidcSignInException("HomePort couldn't bring your account up to date with SHIP. Try again in a minute, or ask an admin.");
        }
    }

    /// <summary>
    /// Before somebody links an account by hand: only to the SHIP that HomePort follows, and never to a person whose
    /// account is another one, or an account that is somebody else's.
    /// </summary>
    public static async Task CheckLinkAsync(HomePortDb db, string providerId, OidcIdentity identity, int userId, CancellationToken cancellationToken)
    {
        if (await LinkProblemAsync(db, providerId, identity.Issuer, identity.Subject, userId, cancellationToken) is not null)
        {
            // No names here: whoever links their own account may not know the others.
            throw new OidcSignInException("Following SHIP, HomePort doesn't link this: it only takes sign-ins from that SHIP, and only one account for each person. Ask an admin.");
        }
    }

    /// <summary>The same check with its reason, for an Admin.</summary>
    public static async Task<string?> LinkProblemAsync(HomePortDb db, string providerId, string issuer, string subject, int userId, CancellationToken cancellationToken) =>
        !await ShipMode.IsShipAsync(db, providerId, issuer, cancellationToken) ? $"{ShipMode.OnlyShip} The SHIP it follows is {await ShipMode.AddressAsync(db, cancellationToken)}."
        : !Guid.TryParse(subject, out var id) ? "SHIP's subject is the person's objectGUID, for example 3f2b7c1e-0000-0000-0000-000000000000."
        : (await ShipTies.LoadAsync(db, cancellationToken)).CheckLink(id, userId);

    private static async Task CheckProviderAsync(HomePortDb db, string providerId, string issuer, CancellationToken cancellationToken)
    {
        if (!await ShipMode.IsShipAsync(db, providerId, issuer, cancellationToken))
        {
            throw new OidcSignInException("HomePort takes its people from SHIP, so sign in with SHIP. If you did, its address isn't the one HomePort follows: ask an admin.");
        }
    }

    private static Guid IdOf(OidcIdentity identity) => Guid.TryParse(identity.Subject, out var id)
        ? id
        : throw new OidcSignInException("SHIP didn't say who you are in a way HomePort understands. Update SHIP.");

    /// <summary>
    /// How such a link ends in the audit log. Nobody is told: the Admin who turned this on let SHIP say whose account it is,
    /// and everybody's first sign-in after that makes one.
    /// </summary>
    public const string ByShipsId = "by the id SHIP has for them";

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
        db.AuditLog.Add(new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = OidcAccounts.LinkAction, Detail = $"Linked {providerId} {ByShipsId}" });
    }

    [LoggerMessage(EventId = 784, Level = LogLevel.Warning, Message = "SHIP directory: reading SHIP for a sign-in failed, so the last good copy decides")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 787, Level = LogLevel.Error, Message = "SHIP directory: couldn't bring the accounts up to date for a sign-in, so it's refused")]
    private static partial void LogFollowFailed(ILogger logger, Exception exception);
}
