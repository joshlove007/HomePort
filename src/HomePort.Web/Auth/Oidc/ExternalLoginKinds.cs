using HomePort.Import;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// <see cref="Data.ExternalLogin"/> rows that aren't single sign-on: directory links from LDAP sign-in and the importer's
/// record of which Organizr user an account came from. They don't count as an account's SSO link, aren't listed as
/// linked sign-ins and can't be removed from the single sign-on pages.
/// </summary>
internal static class ExternalLoginKinds
{
    public const string Directory = "ldap";

    public static readonly string[] NotSso = [Directory, OrganizrImport.ImportProvenanceProvider];

    public static bool IsSso(string provider) => !NotSso.Contains(provider, StringComparer.Ordinal);
}
