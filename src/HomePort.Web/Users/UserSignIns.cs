using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// How an admin repairs someone's way in: reset their two-factor sign-in, link the account to the directory, remove
/// its single sign-on links. The Users page buttons run these through <c>AdminPage.RunAsCallerAsync</c> (the caller as
/// they are now, one write transaction) and the <c>admin</c> command with a full Admin caller. All of them are Admin
/// only: they decide who can get into an account.
/// </summary>
internal static class UserSignIns
{
    public const string AdminOnly = "Only Admins can change how someone signs in.";

    /// <summary>The links <see cref="RemoveLinksAsync"/> removed, and whether the account can still sign in another way.</summary>
    /// <param name="Removed">How many links went.</param>
    /// <param name="CanStillSignIn">Whether there is another way in.</param>
    /// <param name="ComesBack">A link to the SHIP that HomePort follows was removed, and HomePort knows the person another way, so their next sign-in links it again.</param>
    internal sealed record Removal(int Removed, bool CanStillSignIn, bool ComesBack = false);

    /// <summary>Turns off the user's two-factor sign-in (<see cref="TwoFactorReset"/>), for a lost phone.</summary>
    public static async Task<AdminError?> ResetTwoFactorAsync(IServiceProvider services, CurrentUser caller, int userId, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return NotAdmin;
        }

        var db = services.GetRequiredService<HomePortDb>();
        if (await db.Users.AnyAsync(u => u.Id == userId && u.IsLocalAccount, cancellationToken))
        {
            return new AdminError(StatusCodes.Status409Conflict, LocalAccount.KeepsTwoFactor);
        }

        if (TwoFactorReset.IsOwn(caller, userId))
        {
            return new AdminError(StatusCodes.Status409Conflict, TwoFactorReset.OwnNeedsCode);
        }

        return await TwoFactorReset.ResetAsync(db, services.GetRequiredService<SecretStore>(), services.GetRequiredService<TimeProvider>(), userId, caller, cancellationToken)
            ? null
            : NotFound;
    }

    /// <summary>Links the user to the configured directory under their own user name (<see cref="DirectoryLinks.LinkAsync"/>).</summary>
    public static async Task<AdminError?> LinkDirectoryAsync(IServiceProvider services, CurrentUser caller, int userId, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return NotAdmin;
        }

        var db = services.GetRequiredService<HomePortDb>();
        if (await db.Users.FindAsync([userId], cancellationToken) is not { } user)
        {
            return NotFound;
        }

        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var time = services.GetRequiredService<TimeProvider>();
        if (await DirectoryLinks.LinkAsync(db, ldap, user, time.GetUtcNow().UtcDateTime, cancellationToken) is { } refused)
        {
            return new AdminError(StatusCodes.Status409Conflict, refused);
        }

        AdminAudit.Add(db, caller, time, "user.directory-link", $"{AdminAudit.Describe("User", user.Id, user.Username)}: linked to {PasswordSignIn.DirectoryIssuer(ldap)}");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Makes an account local-only: no directory link or ID remains, and later directory sign-ins cannot link it again.</summary>
    public static async Task<AdminError?> MakeLocalAsync(IServiceProvider services, CurrentUser caller, int userId, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return NotAdmin;
        }

        var db = services.GetRequiredService<HomePortDb>();
        if (await db.Users.FindAsync([userId], cancellationToken) is not { } user)
        {
            return NotFound;
        }

        // It would forget the directory id, which may be what ties the account to its person in SHIP.
        if (await Auth.ShipDirectory.ShipMode.FollowsAsync(db, user, cancellationToken))
        {
            return new AdminError(StatusCodes.Status409Conflict, Auth.ShipDirectory.ShipMode.OnlyShip, Code: Auth.ShipDirectory.ShipMode.Code);
        }

        if (user.DirectorySignInDisabled && user.AuthSource == UserRules.LocalSource &&
            !await db.ExternalLogins.AnyAsync(l => l.UserId == userId && l.Provider == DirectoryIdentity.Provider, cancellationToken))
        {
            return null;
        }
        if (string.IsNullOrEmpty(user.PasswordHash))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Set a HomePort password for this account before making it local.");
        }

        var links = await db.ExternalLogins.Where(l => l.UserId == userId && l.Provider == DirectoryIdentity.Provider).ToListAsync(cancellationToken);
        db.ExternalLogins.RemoveRange(links);
        user.AuthSource = UserRules.LocalSource;
        user.DirectorySignInDisabled = true;
        user.DirectoryObjectId = null;
        user.IdentifiersTrusted = false;
        user.RotateSecurityStamp();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "user.directory-unlink",
            $"{AdminAudit.Describe("User", user.Id, user.Username)}: made local; directory sign-in is off");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Removes the user's single sign-on links, or with <paramref name="provider"/> only that provider's link (the
    /// directory's is <c>ldap</c>). The importer's provenance record is never removed. Nobody removes their own last way
    /// to sign in; someone else's account may be left without one (the result says so), like disabling it. Removing a
    /// single sign-on link also ends the sessions signed in with it, and stops trusting the account's username and email for automatic linking
    /// (<see cref="User.IdentifiersTrusted"/>), so only an explicit link brings that sign-in back. <paramref name="files"/>
    /// is what <see cref="SignInMethods.PrepareAsync"/> read before the caller's write transaction.
    /// </summary>
    public static async Task<(Removal? Result, AdminError? Error)> RemoveLinksAsync(
        IServiceProvider services, CurrentUser caller, int userId, string? provider, SecretFiles files, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return (null, NotAdmin);
        }

        if (provider == HomePort.Import.OrganizrImport.ImportProvenanceProvider)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, "That's the importer's record of where the account came from, not a way to sign in."));
        }

        var db = services.GetRequiredService<HomePortDb>();
        if (await db.Users.FindAsync([userId], cancellationToken) is not { } user)
        {
            return (null, NotFound);
        }

        var links = (await db.ExternalLogins.Where(l => l.UserId == userId).ToListAsync(cancellationToken))
            .Where(l => provider is null ? ExternalLoginKinds.IsSso(l.Provider) : l.Provider == provider)
            .ToList();
        if (caller.Id == userId && links.Any(l => ExternalLoginKinds.IsSso(l.Provider)))
        {
            // Their own needs them to confirm it's them, which that page asks for.
            return (null, new AdminError(StatusCodes.Status409Conflict, OidcAdminActions.ConfirmFirst));
        }

        var canStillSignIn = await SignInMethods.HasAnyAsync(
            services, user, [.. links.Select(l => l.Id)], withoutDirectoryId: links.Count > 0 && provider == DirectoryIdentity.Provider, files, cancellationToken);
        if (links.Count > 0 && caller.Id == userId && !canStillSignIn)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, OidcAdminActions.LastSignInMethod));
        }

        if (links.Count > 0)
        {
            db.ExternalLogins.RemoveRange(links);
            user.RotateSecurityStamp();
            // Unlinking never makes the stored password work where it didn't (a directory account's is a copy of its
            // directory password); only MakeLocalAsync does that.
            if (provider == DirectoryIdentity.Provider)
            {
                user.DirectoryObjectId = null;
            }
            // Otherwise the next sign-in with the provider would link the account again by its name or email.
            if (links.Any(l => ExternalLoginKinds.IsSso(l.Provider)))
            {
                user.IdentifiersTrusted = false;
            }

            var removed = string.Join(", ", links.Select(l => l.Provider).Order(StringComparer.Ordinal));
            AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "user.links-removed", $"{AdminAudit.Describe("User", user.Id, user.Username)}: {removed}");
            await db.SaveChangesAsync(cancellationToken);
            foreach (var link in links.Where(l => ExternalLoginKinds.IsSso(l.Provider)))
            {
                await LinkedSignIns.EndSessionsAsync(db, userId, link.Provider, cancellationToken);
            }
        }

        var comesBack = canStillSignIn && !user.IsLocalAccount && await Auth.ShipDirectory.ShipMode.HasShipLinkAsync(db, links, cancellationToken);
        return (new Removal(links.Count, canStillSignIn, comesBack), null);
    }

    private static AdminError NotAdmin => new(StatusCodes.Status403Forbidden, AdminOnly);

    private static AdminError NotFound => new(StatusCodes.Status404NotFound, "User was not found");

    /// <summary>The ids of users with two-factor sign-in on (a stored TOTP secret), for the Users page.</summary>
    public static async Task<HashSet<int>> WithTwoFactorAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        const string prefix = "users.", suffix = ".totpSecret";
        var names = await db.Secrets.AsNoTracking()
            .Where(s => s.Name.StartsWith(prefix) && s.Name.EndsWith(suffix))
            .Select(s => s.Name)
            .ToListAsync(cancellationToken);
        return [.. names
            .Where(name => name.Length > prefix.Length + suffix.Length)
            .Select(name => int.TryParse(name.AsSpan()[prefix.Length..^suffix.Length], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0)];
    }
}
