using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Finds, links or creates the HomePort user for an SSO identity. Follows docs/spec/auth-and-sso.md §6.2 step 7 with
/// the hardening from §9 items 7 and 9: once linked, only <c>(provider, issuer, subject)</c> counts, so a renamed
/// username or email at the identity provider never moves the link; linking by username or email happens only for an
/// account that has no link to this provider yet, never for admins; locked and disabled accounts are refused.
/// </summary>
internal static class OidcAccounts
{
    public static async Task<User> FindOrCreateAsync(
        HomePortDb db, OidcSettings settings, string providerId, string providerName, OidcIdentity identity, int? mappedGroup, bool updateGroups, DateTime now, CancellationToken cancellationToken)
    {
        var link = await db.ExternalLogins.Include(l => l.User)
            .FirstOrDefaultAsync(l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);

        User user;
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

            if (await db.ExternalLogins.AnyAsync(l => l.UserId == candidate.Id && l.Provider == providerId, cancellationToken))
            {
                throw new OidcSignInException(
                    $"This HomePort account is already linked to a different {providerName} identity. Ask an admin to remove the old link.");
            }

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
            // For example the same person's first sign-in finishing twice at once (the link is unique).
            throw new OidcSignInException($"{OidcErrors.CannotLink}. Please try again.");
        }

        return user;
    }

    /// <summary>Links an identity to a user who is already signed in (how admins turn on SSO for themselves).</summary>
    public static async Task LinkToAsync(HomePortDb db, string providerId, string providerName, OidcIdentity identity, int userId, DateTime now, CancellationToken cancellationToken)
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
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>A user to link by username, then (when allowed) by email. Several users sharing the email means none.</summary>
    private static async Task<User?> FindLinkCandidateAsync(HomePortDb db, OidcSettings settings, OidcIdentity identity, CancellationToken cancellationToken)
    {
        // Username and email use NOCASE collation, so these compare case-insensitively.
        var byName = await db.Users.FirstOrDefaultAsync(u => u.Username == identity.Username, cancellationToken);
        if (byName is not null || !settings.LinkExistingUsers || string.IsNullOrEmpty(identity.Email))
        {
            return byName;
        }

        var byEmail = await db.Users.Where(u => u.Email == identity.Email).Take(2).ToListAsync(cancellationToken);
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
