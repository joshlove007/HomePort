using System.Data;
using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// What a single sign-on saves on the account just before its session starts: the group mapping for the identity
/// <paramref name="Issuer"/>/<paramref name="Subject"/> and the provider's <paramref name="Attributes"/> (names and
/// addresses), held back until any second step is done. <paramref name="Connection"/> is the provider's connection
/// (<see cref="OidcConnection.IdOf"/>) that answered: once HomePort uses another, this no longer counts, since its
/// <c>sid</c> would pass for one of the new provider's. <paramref name="Started"/> is when the sign-in began (a logout
/// naming the person after that ends it). <paramref name="LinkAdminVouched"/> is set when an admin account is to be
/// linked automatically then, with whether the provider vouches for its names, and <paramref name="PreviewClaims"/> are
/// that sign-in's claims for the attribute preview.
/// </summary>
internal sealed record OidcAccountUpdate(
    string Issuer, string Subject, string Connection, MappedLevel MappedGroup, bool UpdateGroups, DateTimeOffset Started, HomePort.Web.Users.Identity.IdentityValues? Attributes = null,
    bool? LinkAdminVouched = null, System.Text.Json.JsonElement? PreviewClaims = null);

/// <summary>
/// Finds, links or creates the HomePort user for an SSO identity. Follows docs/spec/auth-and-sso.md §6.2 step 7 with
/// the hardening from §9 items 7 and 9: once linked, only <c>(provider, issuer, subject)</c> counts, so a renamed
/// username or email at the identity provider never moves the link. Linking by username or email happens only on an
/// account's first SSO link of any provider, never for admins (unless the provider may link them, <c>LinkAdmins</c>),
/// and only for accounts whose username and email come from
/// a source HomePort trusts (<see cref="User.IdentifiersTrusted"/>). Other accounts (people can edit their own name and
/// email without proof), accounts another provider created and accounts that already use single sign-on gain further
/// links only through an explicit link by their signed-in owner. Locked and disabled accounts are refused, and an
/// update-on-login mapping never demotes the last active Admin.
/// </summary>
internal static partial class OidcAccounts
{
    /// <summary>
    /// The account an SSO identity signs in to: the one it's linked to, or on its first sign-in a matching account it then
    /// gets linked to. Null when there's none and new accounts are made: a first sign-in makes its account only once it
    /// has passed its second step (<see cref="NewAccountAsync"/>, then <see cref="CreateAsync"/>). Throws when the identity
    /// can't sign in. Here and below, <paramref name="connection"/> is the provider's connection that answered
    /// (<see cref="OidcConnection.IdOf"/>): with another one by the time of the write, nothing is saved.
    /// </summary>
    public static Task<User?> FindOrLinkAsync(
        HomePortDb db, OidcSettings settings, string providerId, string connection, string providerName, OidcIdentity identity, MappedLevel mappedGroup, bool updateGroups, bool linkAdmins,
        DateTime now, ILogger logger, CancellationToken cancellationToken, Action<User>? onLinked = null) =>
        InWriteLockAsync(db, providerId, connection, () => FindOrLinkLockedAsync(db, settings, providerId, providerName, identity, mappedGroup, updateGroups, linkAdmins, now, logger, onLinked, cancellationToken), cancellationToken);

    /// <summary>
    /// The account a first sign-in would make, not saved: its user name, address and group, for the two-factor rules to be
    /// judged on. Throws when it couldn't be made (the name or address belongs to another account).
    /// </summary>
    public static async Task<User> NewAccountAsync(
        HomePortDb db, OidcSettings settings, string providerName, OidcIdentity identity, MappedLevel mappedGroup, DateTime now, CancellationToken cancellationToken)
    {
        // Every check below is on the name exactly as it will be stored (cut to the column's length).
        var username = StoredUsername(identity.Username);

        // The name wasn't trusted enough to link to that account, so it can't be used for a new one either.
        if (await db.Users.AnyAsync(u => u.Username == username, cancellationToken))
        {
            throw new OidcSignInException(
                $"A HomePort account with your username already exists but can't be linked to {providerName} automatically. Sign in to it another way and link {providerName} under Account > Security, or ask an admin.");
        }

        // Nor may a new account's name be another account's principal name or address: typed at the password sign-in,
        // it would then find the wrong account.
        if (await AccountLookup.TakenByAsync(db, username, 0, cancellationToken) is not null)
        {
            throw new OidcSignInException(
                $"Your {providerName} username is already the long sign-in name or email address of another HomePort account, so no new account was made for you. Ask an admin.");
        }

        // Only an address the provider vouches for, and only one no other account has as a name or address: an
        // unverified claim must never take someone else's address (and with it their password sign-in by address).
        var email = identity.TrustedEmail?.Trim() is { Length: > 0 and <= 254 } trusted && !User.IsReservedEmail(trusted) &&
                    await AccountLookup.TakenByAsync(db, trusted, 0, cancellationToken) is null
            ? trusted
            : null;
        return new User
        {
            Username = username,
            Email = email,
            GroupId = await ExistingGroupAsync(db, mappedGroup.Group, settings, cancellationToken),
            Image = identity.Picture is { Length: <= 1000 } picture && Uri.TryCreate(picture, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps ? picture : null,
            Created = now,
            LastLogin = now,
            AuthSource = "oidc",
        };
    }

    /// <summary>
    /// Makes the account <see cref="NewAccountAsync"/> described as <paramref name="planned"/>, once the sign-in passed its
    /// second step. Everything is checked again inside the write lock: when the identity got linked or a matching account
    /// appeared meanwhile, or the account would now differ (another name, address or group), nothing is made and the
    /// sign-in is refused, to be tried again. So what the two-factor rules were judged on is what gets made. Nor is anything
    /// made once the provider logged this sign-in out (<paramref name="loggedOut"/>).
    /// </summary>
    public static Task<User> CreateAsync(
        HomePortDb db, OidcSettings settings, string providerId, string connection, string providerName, OidcIdentity identity, MappedLevel mappedGroup, User planned, DateTime now,
        Func<bool> loggedOut, CancellationToken cancellationToken) =>
        InWriteLockAsync(db, providerId, connection, async () =>
        {
            // Inside the write lock, as for an existing account (RefreshAsync): a logout that ran first leaves no account.
            if (loggedOut())
            {
                throw new OidcSignInException(OidcFlow.EndedWhileFinishing);
            }

            var tryAgain = new OidcSignInException($"{OidcErrors.CannotLink}. Please try again.");
            if (await db.ExternalLogins.AnyAsync(l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken) ||
                await FindLinkCandidateAsync(db, settings, identity, cancellationToken) is not null)
            {
                throw tryAgain;
            }

            var user = await NewAccountAsync(db, settings, providerName, identity, await HoldingAsync(db, providerId, mappedGroup, cancellationToken), now, cancellationToken);
            if (user.Username != planned.Username || user.Email != planned.Email || user.GroupId != planned.GroupId)
            {
                throw tryAgain;
            }

            db.Users.Add(user);
            db.ExternalLogins.Add(NewLink(providerId, identity, user, now));
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // The unique indexes on the link and the user name back up the checks above.
                throw tryAgain;
            }

            // Once it has an id; still inside the write lock, so it commits with the account.
            db.AuditLog.Add(AdminAudit.CreatedAtSignIn(user, $"with {providerId}", now));
            await db.SaveChangesAsync(cancellationToken);
            return user;
        }, cancellationToken);

    /// <summary>
    /// Links an identity to a user who is signed in and asked for it (how admins turn on SSO for themselves). Their session
    /// must still be there, and the account's security stamp the one they confirmed it was them under.
    /// </summary>
    public static Task LinkToAsync(
        HomePortDb db, string providerId, string connection, string providerName, OidcIdentity identity, int userId, string sessionId, string expectedStamp, DateTime now,
        CancellationToken cancellationToken, Action<User>? onLinked = null) =>
        InWriteLockAsync(db, providerId, connection, async () =>
        {
            if (await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken) != expectedStamp ||
                !await db.Sessions.AnyAsync(s => s.Id == sessionId && s.UserId == userId && !s.Revoked && s.Expires > now, cancellationToken))
            {
                throw new OidcSignInException(LinkEnded);
            }

            await LinkToLockedAsync(db, providerId, providerName, identity, userId, now, onLinked, cancellationToken);
            return true;
        }, cancellationToken);

    public const string LinkAction = "oidc.link";

    public const string LinkProviderChanged = "The settings for this sign-in changed before the link was finished, so nothing was linked. Start again under Account > Security.";

    public const string LinkEnded = "Your session or your account changed before the link was finished, so nothing was linked. Start again under Account > Security.";

    /// <summary>Why this identity can't be linked to the account, or null: it's another account's, the account has another one there, or it's the Local account.</summary>
    public static async Task<string?> LinkProblemAsync(HomePortDb db, string providerId, string providerName, OidcIdentity identity, int userId, CancellationToken cancellationToken)
    {
        if (await db.Users.AnyAsync(u => u.Id == userId && u.IsLocalAccount, cancellationToken))
        {
            return LocalAccount.NoOtherSignIn;
        }

        var owner = await db.ExternalLogins.Where(l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject)
            .Select(l => (int?)l.UserId).FirstOrDefaultAsync(cancellationToken);
        return owner is not null
            ? owner == userId ? null : $"This {providerName} identity is already linked to another HomePort account."
            : await db.ExternalLogins.AnyAsync(l => l.UserId == userId && l.Provider == providerId, cancellationToken) ? OtherIdentity(providerName) : null;
    }

    private static string OtherIdentity(string providerName) => $"Your account is already linked to a different {providerName} identity. Remove that link first.";

    /// <summary>
    /// A re-check of a signed-in session, or a sign-in about to start its session: the identity must still be linked to
    /// <paramref name="userId"/>, the account may still sign in (with <paramref name="expectedStamp"/>, its security stamp
    /// must still be that one; with <paramref name="liveSessionId"/>, that session must not have been revoked; with
    /// <paramref name="loggedOut"/>, the provider mustn't have logged this sign-in out), and the group mapping applies.
    /// Returns the account's group and security stamp afterwards (a promotion may change the stamp). Throws
    /// <see cref="OidcSignInException"/> otherwise, having changed nothing.
    /// </summary>
    public static Task<(int Group, string Stamp)> RefreshAsync(
        HomePortDb db, OidcSettings settings, string providerId, string connection, string providerName, string issuer, string subject, MappedLevel mappedGroup, bool updateGroups, int userId, DateTime now, ILogger logger, CancellationToken cancellationToken,
        string? expectedStamp = null, string? liveSessionId = null, Func<bool>? loggedOut = null, bool? linkAdminVouched = null, Action<User>? onLinked = null) =>
        InWriteLockAsync(db, providerId, connection, async () =>
        {
            // Inside the write lock, so a password reset, "sign out everywhere" or logout committed meanwhile can't be undone by the mapping.
            if ((expectedStamp is not null &&
                 await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken) != expectedStamp) ||
                loggedOut?.Invoke() == true)
            {
                throw new OidcSignInException(OidcFlow.EndedWhileFinishing);
            }

            if (liveSessionId is not null && !await db.Sessions.AnyAsync(s => s.Id == liveSessionId && !s.Revoked, cancellationToken))
            {
                throw new OidcSignInException("This session was signed out meanwhile.");
            }

            if (linkAdminVouched is { } vouched)
            {
                await AddAdminLinkAsync(db, providerId, providerName, issuer, subject, userId, vouched, now, onLinked, cancellationToken);
            }

            var link = await db.ExternalLogins.Include(l => l.User)
                .FirstOrDefaultAsync(l => l.Provider == providerId && l.Issuer == issuer && l.Subject == subject, cancellationToken);
            if (link?.User is not { } user || user.Id != userId)
            {
                throw new OidcSignInException($"{providerName} answered for a different account.");
            }

            // The sign-in may already track this account from before the lock; what counts is the row as it is now.
            await db.Entry(user).ReloadAsync(cancellationToken);
            CheckCanSignIn(user);
            // While HomePort follows SHIP, only the level links decide.
            if (updateGroups && (await HoldingAsync(db, providerId, mappedGroup, cancellationToken)).For(user.GroupId) is { } group && !await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
            {
                await ApplyMappedGroupAsync(db, user, await ExistingGroupAsync(db, group, settings, cancellationToken), providerId, providerName, now, logger, cancellationToken, liveSessionId);
                await db.SaveChangesAsync(cancellationToken);
            }

            return (user.GroupId, user.SecurityStamp);
        }, cancellationToken);

    /// <summary>
    /// The group <see cref="RefreshAsync"/> would leave <paramref name="user"/> in, last-Admin rule included, without
    /// changing anything: the two-factor rules are judged on it before the mapping is saved.
    /// </summary>
    public static async Task<int> GroupAfterMappingAsync(HomePortDb db, OidcSettings settings, User user, MappedLevel mappedGroup, bool updateGroups, CancellationToken cancellationToken)
    {
        if (!updateGroups || mappedGroup.For(user.GroupId) is not { } mapped || await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
        {
            return user.GroupId;
        }

        var group = await ExistingGroupAsync(db, mapped, settings, cancellationToken);
        return await KeepsLastAdminAsync(db, user, group, cancellationToken) ? user.GroupId : group;
    }

    // Serializable makes SQLite start with BEGIN IMMEDIATE, taking the write lock before the first read, so the "not
    // linked yet" checks and the insert that relies on them can't interleave with another sign-in doing the same.
    private static async Task<T> InWriteLockAsync<T>(HomePortDb db, string providerId, string connection, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await OidcConnection.CheckAsync(db, providerId, connection, cancellationToken);
        var result = await work();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // Every level a sign-in saves goes through here, inside the write lock: a mapping held since the provider answered doesn't count.
    private static async Task<MappedLevel> HoldingAsync(HomePortDb db, string providerId, MappedLevel mapped, CancellationToken cancellationToken)
    {
        var store = new SettingsStore(db, TimeProvider.System);
        var provider = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(providerId), cancellationToken);
        return mapped.Holding(provider.Holds, provider.MappingTable(await store.GetAsync<OidcSettings>(OidcSettings.Section, cancellationToken)));
    }

    private static async Task<User?> FindOrLinkLockedAsync(
        HomePortDb db, OidcSettings settings, string providerId, string providerName, OidcIdentity identity, MappedLevel mappedGroup, bool updateGroups, bool linkAdmins,
        DateTime now, ILogger logger, Action<User>? onLinked, CancellationToken cancellationToken)
    {
        mappedGroup = await HoldingAsync(db, providerId, mappedGroup, cancellationToken);
        var link = await db.ExternalLogins.Include(l => l.User)
            .FirstOrDefaultAsync(l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);

        User user;
        var conflictMessage = $"{OidcErrors.CannotLink}. Please try again.";
        if (link?.User is { } linked)
        {
            user = linked;
            CheckCanSignIn(user);
            // Whether this sign-in vouched for its names decides what the provider may manage (an Entra guest doesn't).
            link.IdentifiersVouched = identity.IdentifiersVouched;
            if (updateGroups && mappedGroup.For(user.GroupId) is { } group)
            {
                await ApplyMappedGroupAsync(db, user, await ExistingGroupAsync(db, group, settings, cancellationToken), providerId, providerName, now, logger, cancellationToken);
            }
        }
        else if (await FindLinkCandidateAsync(db, settings, identity, cancellationToken) is { } candidate)
        {
            var admin = GroupLevels.Allows(candidate.GroupId, GroupLevels.CoAdmin);
            if (admin && !linkAdmins)
            {
                throw new OidcSignInException(
                    $"An admin account is never linked to {providerName} automatically. Sign in another way first, then link {providerName} under Account > Security.");
            }

            // Set by the directory, an import or an admin; not by the account's owner or a co-admin.
            if (!candidate.IdentifiersTrusted)
            {
                throw new OidcSignInException(
                    $"The matching HomePort account's username and email weren't confirmed by the directory, an import or an admin, so it isn't linked to {providerName} automatically. Sign in to it the usual way and link {providerName} under Account > Security.");
            }

            if (admin)
            {
                // Linked only after the second step (RefreshAsync), so a refused or abandoned sign-in leaves nothing behind.
                if (await db.ExternalLogins.AnyAsync(l => l.UserId == candidate.Id && l.Provider == providerId, cancellationToken))
                {
                    throw new OidcSignInException($"This HomePort account is already linked to a different {providerName} identity. Ask an admin to remove the old link.");
                }

                CheckCanSignIn(candidate);
                return candidate;
            }

            // Only an account's first single sign-on link is made automatically; after that the owner links explicitly.
            if (await db.ExternalLogins.AnyAsync(l => l.UserId == candidate.Id && !ExternalLoginKinds.NotSso.Contains(l.Provider), cancellationToken))
            {
                throw new OidcSignInException(
                    $"The matching HomePort account already uses single sign-on, so it isn't linked to {providerName} automatically. Sign in to it the usual way and link {providerName} under Account > Security.");
            }

            conflictMessage = $"This HomePort account is already linked to a different {providerName} identity. Ask an admin to remove the old link.";

            user = candidate;
            CheckCanSignIn(user);
            if (updateGroups && mappedGroup.For(user.GroupId) is { } group)
            {
                await ApplyMappedGroupAsync(db, user, await ExistingGroupAsync(db, group, settings, cancellationToken), providerId, providerName, now, logger, cancellationToken);
            }

            db.ExternalLogins.Add(NewLink(providerId, identity, user, now));
            db.AuditLog.Add(new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = LinkAction, Detail = $"Linked {providerId} automatically" });
            onLinked?.Invoke(user);
        }
        else if (settings.AutoCreateUsers)
        {
            // A new account, made only once the sign-in passed its second step.
            return null;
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

    private static async Task LinkToLockedAsync(HomePortDb db, string providerId, string providerName, OidcIdentity identity, int userId, DateTime now, Action<User>? onLinked, CancellationToken cancellationToken)
    {
        var user = await db.Users.FindAsync([userId], cancellationToken) ?? throw new OidcSignInException(OidcErrors.CannotLink);
        CheckCanSignIn(user);
        if (await LinkProblemAsync(db, providerId, providerName, identity, userId, cancellationToken) is { } problem)
        {
            throw new OidcSignInException(problem);
        }

        // Inside the lock: HomePort may have started following SHIP, or tied this person to an account, since the answer came.
        if (await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
        {
            await ShipDirectory.ShipAccountSignIn.CheckLinkAsync(db, providerId, identity, userId, cancellationToken);
        }

        var existing = await db.ExternalLogins.FirstOrDefaultAsync(
            l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);
        if (existing is not null)
        {
            existing.IdentifiersVouched = identity.IdentifiersVouched;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        db.ExternalLogins.Add(NewLink(providerId, identity, user, now));
        db.AuditLog.Add(new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = LinkAction, Detail = $"Linked {providerId}" });
        onLinked?.Invoke(user);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another link finished first: (user, provider) and the identity are unique.
            throw new OidcSignInException(OtherIdentity(providerName));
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
        var byEmail = await db.Users.Where(u => u.Email == email && u.IdentifiersTrusted).Take(2).ToListAsync(cancellationToken);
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

    /// <summary>
    /// Moves the user to the mapped group, unless that would leave no active Admin: then they keep Admin, sign in as
    /// usual, and the audit log and the log say how to fix the mapping. Runs inside the write lock, so the count holds.
    /// </summary>
    private static async Task ApplyMappedGroupAsync(
        HomePortDb db, User user, int group, string providerId, string providerName, DateTime now, ILogger logger, CancellationToken cancellationToken,
        string? keepSessionId = null)
    {
        if (await KeepsLastAdminAsync(db, user, group, cancellationToken))
        {
            LogKeptLastAdmin(logger, user.Username, providerName, group);
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                UserId = user.Id,
                Username = user.Username,
                Action = "oidc.lastAdminKept",
                Detail = $"{providerName}'s group mapping says group {group}, but this is the last active Admin, so they stay Admin. Make another account Admin or map their {providerName} group to 0.",
            });
            return;
        }

        if (user.GroupId != group)
        {
            // A promotion keeps no directory password copy; this sign-in is its way back in.
            var promoted = group <= GroupLevels.CoAdmin && group < user.GroupId &&
                           await DirectoryPasswordCopy.IsKeptOnPromotionAsync(db, user, cancellationToken);
            if (promoted)
            {
                await DirectoryGroups.DirectoryGroupSync.ForgetPasswordCopyAtSingleSignOnAsync(db, user, keepSessionId, cancellationToken);
            }

            // Written like an admin's group change, so the security alerts follow it in order (a new Admin, a role).
            db.AuditLog.Add(AdminAudit.MappedGroup(
                user, user.GroupId, group, $"{providerId} group mapping", now, promoted ? [DirectoryGroups.DirectoryGroupSync.PasswordCleared] : null));
            user.GroupId = group;
        }
    }

    // Moving the last active Admin out of Admin would leave nobody to run HomePort.
    private static async Task<bool> KeepsLastAdminAsync(HomePortDb db, User user, int group, CancellationToken cancellationToken) =>
        user.GroupId == GroupLevels.Admin && group != GroupLevels.Admin &&
        !await db.Users.AnyAsync(u => u.Id != user.Id && u.GroupId == GroupLevels.Admin && !u.Disabled && !u.Locked, cancellationToken);

    [LoggerMessage(EventId = 412, Level = LogLevel.Warning, Message = "OIDC: {Username} stays Admin although the {Provider} group mapping says group {Group}: they are the last active Admin. Make another account Admin or map their group to 0.")]
    private static partial void LogKeptLastAdmin(ILogger logger, string username, string provider, int group);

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

    // An admin's automatic link (LinkAdmins), made only once the second step passed; the conditions are checked again
    // inside the caller's write lock.
    private static async Task AddAdminLinkAsync(
        HomePortDb db, string providerId, string providerName, string issuer, string subject, int userId, bool vouched, DateTime now, Action<User>? onLinked, CancellationToken cancellationToken)
    {
        if (await db.ExternalLogins.AnyAsync(l => l.Provider == providerId && l.Issuer == issuer && l.Subject == subject, cancellationToken))
        {
            return;
        }

        var user = await db.Users.FindAsync([userId], cancellationToken) ?? throw new OidcSignInException(OidcErrors.CannotLink);
        await db.Entry(user).ReloadAsync(cancellationToken);
        if (!user.IdentifiersTrusted || !GroupLevels.Allows(user.GroupId, GroupLevels.CoAdmin) ||
            await db.ExternalLogins.AnyAsync(l => l.UserId == userId && l.Provider == providerId, cancellationToken))
        {
            throw new OidcSignInException($"{OidcErrors.CannotLink}. Please try again.");
        }

        db.ExternalLogins.Add(new ExternalLogin { Provider = providerId, Issuer = issuer, Subject = subject, UserId = userId, Linked = now, IdentifiersVouched = vouched });
        user.LastLogin = now;
        db.AuditLog.Add(new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = LinkAction, Detail = $"Linked {providerId} automatically (admin account)" });
        onLinked?.Invoke(user);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static ExternalLogin NewLink(string providerId, OidcIdentity identity, User user, DateTime now) => new()
    {
        Provider = providerId,
        Issuer = identity.Issuer,
        Subject = identity.Subject,
        User = user,
        Linked = now,
        IdentifiersVouched = identity.IdentifiersVouched,
    };

    /// <summary>A new account's user name as the column holds it: at most 100 characters, no surrogate pair cut in half, trimmed.</summary>
    internal static string StoredUsername(string username)
    {
        var cut = username.Length <= 100 ? username : username[..(char.IsHighSurrogate(username[99]) ? 99 : 100)];
        return cut.Trim();
    }
}
