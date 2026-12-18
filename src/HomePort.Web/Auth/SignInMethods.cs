using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth;

/// <summary>
/// Whether an account still has a way to sign in, by the rules sign-in itself applies, so nobody removes their own last
/// one by accident. Counted: a single sign-on link sign-in would accept right now (see <see cref="SsoLinkWorks"/>); a
/// directory link in the configured directory under the account's own user name (Admins and Co-Admins only as directory
/// accounts, auth-and-sso.md §9 item 11); a local password, unless the directory is the only thing checked (<c>external</c>).
/// </summary>
internal static class SignInMethods
{
    /// <summary>
    /// True when <paramref name="user"/> could still sign in without the links in <paramref name="withoutLinkIds"/>. Uses
    /// the database, settings and discovery cache of <paramref name="services"/> (one scope); never goes to the network,
    /// so call <see cref="LoadDiscoveryAsync"/> first.
    /// </summary>
    public static async Task<bool> HasAnyAsync(IServiceProvider services, User user, IReadOnlyCollection<int> withoutLinkIds, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == user.Id && !withoutLinkIds.Contains(l.Id))
            .ToListAsync(cancellationToken);

        var oidc = await OidcConfig.LoadAsync(settings, cancellationToken);
        var cache = services.GetService<IMemoryCache>();
        var certificates = services.GetService<EntraCertificate>();
        if (links.Any(l => ExternalLoginKinds.IsSso(l.Provider) && SsoLinkWorks(oidc, cache, certificates, l)))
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

    /// <summary>
    /// Reads every usable provider's discovery document into sign-in's cache (a cached one is reused), so that
    /// <see cref="HasAnyAsync"/> right after can tell which links work. A provider that can't be read is skipped: sign-in
    /// couldn't use it either, so its links don't count. May wait on the network, so call it before a write transaction.
    /// </summary>
    public static async Task LoadDiscoveryAsync(IServiceScopeFactory scopes, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var oidc = scope.ServiceProvider.GetService<OidcHttp>();
        if (oidc is null)
        {
            return;
        }

        var config = await OidcConfig.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken);
        await Task.WhenAll(config.UsableProviders()
            .Where(p => !string.IsNullOrWhiteSpace(p.Settings.ClientId))
            .Select(p => p.Preset.DiscoveryUrlFor(p.Settings))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(async url =>
            {
                try
                {
                    await oidc.GetDiscoveryAsync(url, fresh: false, cancellationToken);
                }
                catch (Exception exception) when (exception is OidcConfigurationException or HttpRequestException or System.Text.Json.JsonException or NotSupportedException ||
                                                  (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    // Sign-in couldn't use this provider either; its links don't count.
                }
            }));
    }

    /// <summary>
    /// Whether sign-in would accept <paramref name="link"/> now: its provider is switched on, has the client id and
    /// discovery URL the flow needs (<see cref="OidcFlow.StartAsync"/>) and, for Entra with a certificate, a certificate
    /// HomePort can read (the token exchange refuses without one), and the discovery document sign-in has cached
    /// (what it checks the tokens' issuer against, and so what links are matched on) is complete and names the link's
    /// issuer. Without a cached document the issuer isn't known, so the link doesn't count.
    /// </summary>
    private static bool SsoLinkWorks(OidcConfig oidc, IMemoryCache? cache, EntraCertificate? certificates, ExternalLogin link)
    {
        if (!oidc.IsUsable(link.Provider) || OidcPresets.Find(link.Provider) is not { } preset)
        {
            return false;
        }

        var provider = oidc.GetProvider(preset.Id);
        if (preset.IsEntra && provider.UsesCertificate && certificates?.Current is null)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(provider.ClientId) &&
               preset.DiscoveryUrlFor(provider) is { } discoveryUrl &&
               cache is not null &&
               OidcHttp.CachedDiscovery(cache, discoveryUrl) is { } discovery &&
               discovery.MissingField() is null &&
               discovery.Issuer == link.Issuer;
    }
}
