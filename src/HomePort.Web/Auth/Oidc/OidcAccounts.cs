using System.Data;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Finds, links or creates the HomePort user for an SSO identity. Follows docs/spec/auth-and-sso.md §6.2 step 7 with
/// the hardening from §9 items 7 and 9: once linked, only <c>(provider, issuer, subject)</c> counts, so a renamed
/// username or email at the identity provider never moves the link. Linking by username or email happens only on an
/// account's first SSO link of any provider, never for admins, and only for accounts HomePort itself vouches for
/// (<see cref="AutoLinkableSources"/>): an account that already uses single sign-on, or that another provider created
/// with whatever email it claimed, gains further links only through an explicit link by its signed-in owner. Locked and
/// disabled accounts are refused.
/// </summary>
internal static class OidcAccounts
{
    /// <summary>Where an account must come from (<see cref="User.AuthSource"/>) for a first SSO sign-in to link to it automatically.</summary>
    private static readonly string[] AutoLinkableSources = ["local", "ldap", "import"];

    /// <summary>The provider name directory (LDAP) sign-in uses for its links; those aren't single sign-on links.</summary>
    private const string DirectoryProvider = "ldap";

    public static Task<User> FindOrCreateAsync(
        HomePortDb db, OidcSettings settings, string providerId, string providerName, OidcIdentity identity, int? mappedGroup, bool updateGroups, DateTime now, CancellationToken cancellationToken) =>
        InWriteLockAsync(db, () => FindOrCreateLockedAsync(db, settings, providerId, providerName, identity, mappedGroup, updateGroups, now, cancellationToken), cancellationToken);

    /// <summary>Links an identity to a user who is already signed in (how admins turn on SSO for themselves).</summary>
    public static Task LinkToAsync(HomePortDb db, string providerId, string providerName, OidcIdentity identity, int userId, DateTime now, CancellationToken cancellationToken) =>
        InWriteLockAsync(db, async () =>
        {
            await LinkToLockedAsync(db, providerId, providerName, identity, userId, now, cancellationToken);
            return true;
        }, cancellationToken);

    // Serializable makes SQLite start with BEGIN IMMEDIATE, taking the write lock before the first read, so the "not
    // linked yet" checks and the insert that relies on them can't interleave with another sign-in doing the same.
    private static async Task<T> InWriteLockAsync<T>(HomePortDb db, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var result = await work();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<User> FindOrCreateLockedAsync(
        HomePortDb db, OidcSettings settings, string providerId, string providerName, OidcIdentity identity, int? mappedGroup, bool updateGroups, DateTime now, CancellationToken cancellationToken)
    {
        var link = await db.ExternalLogins.Include(l => l.User)
            .FirstOrDefaultAsync(l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);

        User user;
        var conflictMessage = $"{OidcErrors.CannotLink}. Please try again.";
        if (link?.User is { } linked)
        {
            user = linked;
            CheckCanSignIn(user);
            if (updateGroups && mappedGroup is { } group)
            {
                user.GroupId = await ExistingGroupAsync(db, group, settings, cancellationToken);
            }
        }
        else if (await FindLinkCandidateAsync(db, settings, identity, cancellationToken) is { } candidate)
        {
            if (GroupLevels.Allows(candidate.GroupId, GroupLevels.CoAdmin))
            {
                throw new OidcSignInException(
                    $"An admin account is never linked to {providerName} automatically. Sign in another way first, then link {providerName} from the single sign-on settings.");
            }

            if (!AutoLinkableSources.Contains(candidate.AuthSource, StringComparer.OrdinalIgnoreCase))
            {
                throw new OidcSignInException(
                    $"The matching HomePort account was created by single sign-on with another provider, so it isn't linked to {providerName} automatically. Sign in to it the usual way and link {providerName} from the single sign-on settings.");
            }

            // Only an account's first single sign-on link is made automatically; after that the owner links explicitly.
            if (await db.ExternalLogins.AnyAsync(l => l.UserId == candidate.Id && l.Provider != DirectoryProvider, cancellationToken))
            {
                throw new OidcSignInException(
                    $"The matching HomePort account already uses single sign-on, so it isn't linked to {providerName} automatically. Sign in to it the usual way and link {providerName} from the single sign-on settings.");
            }

            conflictMessage = $"This HomePort account is already linked to a different {providerName} identity. Ask an admin to remove the old link.";

            user = candidate;
            CheckCanSignIn(user);
            if (updateGroups && mappedGroup is { } group)
            {
                user.GroupId = await ExistingGroupAsync(db, group, settings, cancellationToken);
            }

            db.ExternalLogins.Add(NewLink(providerId, identity, user, now));
        }
        else if (settings.AutoCreateUsers)
        {
            // The name wasn't trusted enough to link to that account, so it can't be used for a new one either.
            if (await db.Users.AnyAsync(u => u.Username == identity.Username, cancellationToken))
            {
                throw new OidcSignInException(
                    $"A HomePort account with your username already exists but can't be linked to {providerName} automatically. Sign in to it another way and link {providerName} from the single sign-on settings, or ask an admin.");
            }

            user = new User
            {
                Username = Truncate(identity.Username, 100)!,
                Email = Truncate(identity.Email, 254),
                GroupId = await ExistingGroupAsync(db, mappedGroup, settings, cancellationToken),
                Image = identity.Picture is { Length: <= 1000 } picture && Uri.TryCreate(picture, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps ? picture : null,
                Created = now,
                AuthSource = "oidc",
            };
            db.Users.Add(user);
            db.ExternalLogins.Add(NewLink(providerId, identity, user, now));
        }
        else
        {
            throw new OidcSignInException($"{OidcErrors.CannotLink}: there's no HomePort account for you and new accounts aren't created automatically. Ask an admin to add you.");
        }

        user.LastLogin = now;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The unique indexes on the link and on (user, provider) back up the checks above.
            throw new OidcSignInException(conflictMessage);
        }

        return user;
    }

    private static async Task LinkToLockedAsync(HomePortDb db, string providerId, string providerName, OidcIdentity identity, int userId, DateTime now, CancellationToken cancellationToken)
    {
        var user = await db.Users.FindAsync([userId], cancellationToken) ?? throw new OidcSignInException(OidcErrors.CannotLink);
        CheckCanSignIn(user);

        var existing = await db.ExternalLogins.FirstOrDefaultAsync(
            l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);
        if (existing is not null)
        {
            if (existing.UserId != userId)
            {
                throw new OidcSignInException($"This {providerName} identity is already linked to another HomePort account.");
            }

            return;
        }

        if (await db.ExternalLogins.AnyAsync(l => l.UserId == userId && l.Provider == providerId, cancellationToken))
        {
            throw new OidcSignInException($"Your account is already linked to a different {providerName} identity. Remove that link first.");
        }

        db.ExternalLogins.Add(NewLink(providerId, identity, user, now));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another link finished first: (user, provider) and the identity are unique.
            throw new OidcSignInException($"Your account is already linked to a different {providerName} identity. Remove that link first.");
        }
    }

    /// <summary>
    /// A user to link by the provider's trusted login name, then (when allowed) by a verified email. Several users
    /// sharing the email means none.
    /// </summary>
    private static async Task<User?> FindLinkCandidateAsync(HomePortDb db, OidcSettings settings, OidcIdentity identity, CancellationToken cancellationToken)
    {
        // Username and email use NOCASE collation, so these compare case-insensitively.
        var byName = identity.TrustedUsername is { } name ? await db.Users.FirstOrDefaultAsync(u => u.Username == name, cancellationToken) : null;
        if (byName is not null || !settings.LinkExistingUsers || identity.TrustedEmail is not { } email)
        {
            return byName;
        }

        // Addresses on accounts single sign-on created were never verified by HomePort, so they don't count.
        var byEmail = await db.Users.Where(u => u.Email == email && AutoLinkableSources.Contains(u.AuthSource)).Take(2).ToListAsync(cancellationToken);
        return byEmail.Count == 1 ? byEmail[0] : null;
    }

    /// <summary>The group to give: <paramref name="mapped"/> if that group exists, else the configured default, else the group flagged default.</summary>
    private static async Task<int> ExistingGroupAsync(HomePortDb db, int? mapped, OidcSettings settings, CancellationToken cancellationToken)
    {
        foreach (var candidate in new[] { mapped, settings.DefaultGroupId })
        {
            if (candidate is { } id && await db.Groups.AnyAsync(g => g.Id == id, cancellationToken))
            {
                return id;
            }
        }

        return await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;
    }

    private static void CheckCanSignIn(User user)
    {
        if (user.Disabled)
        {
            throw new OidcSignInException("This account is disabled.");
        }

        if (user.Locked)
        {
            throw new OidcSignInException("This account is locked. Ask an admin to unlock it.");
        }
    }

    private static ExternalLogin NewLink(string providerId, OidcIdentity identity, User user, DateTime now) => new()
    {
        Provider = providerId,
        Issuer = identity.Issuer,
        Subject = identity.Subject,
        User = user,
        Linked = now,
    };

    private static string? Truncate(string? value, int length) => value is null || value.Length <= length ? value : value[..length];
}
