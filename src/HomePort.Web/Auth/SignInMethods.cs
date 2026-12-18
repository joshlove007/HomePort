using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Whether an account still has a way to sign in, by the rules sign-in itself applies, so nobody removes their own last
/// one by accident. Counted: a single sign-on link to a provider people can use right now; a directory link in the
/// configured directory under the account's own user name (Admins and Co-Admins only as directory accounts, auth-and-sso.md
/// §9 item 11); a local password, unless the directory is the only thing checked (<c>external</c>).
/// </summary>
internal static class SignInMethods
{
    /// <summary>True when <paramref name="user"/> could still sign in without the links in <paramref name="withoutLinkIds"/>.</summary>
    public static async Task<bool> HasAnyAsync(HomePortDb db, SettingsStore settings, User user, IReadOnlyCollection<int> withoutLinkIds, CancellationToken cancellationToken)
    {
        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == user.Id && !withoutLinkIds.Contains(l.Id))
            .ToListAsync(cancellationToken);

        var oidc = await OidcConfig.LoadAsync(settings, cancellationToken);
        if (links.Any(l => ExternalLoginKinds.IsSso(l.Provider) && oidc.IsUsable(l.Provider)))
        {
            return true;
        }

        var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var subject = PasswordSignIn.DirectorySubject(DirectoryIdentity.NormalizeName(user.Username));
        var viaDirectory = ldap.UsedForSignIn &&
                           (user.GroupId > GroupLevels.CoAdmin || user.AuthSource == DirectoryIdentity.Provider) &&
                           links.Any(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer && l.Subject == subject);
        var viaPassword = !string.IsNullOrEmpty(user.PasswordHash) && ldap.Mode != LdapSettings.External;
        return viaDirectory || viaPassword;
    }
}
