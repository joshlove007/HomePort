using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// A directory or single sign-on provider that can supply identity attributes. <see cref="Key"/> is the link provider
/// (<c>ldap</c>, <c>entra</c>, ...); a directory link only counts under <see cref="Issuer"/>, the directory configured now.
/// <see cref="Vouching"/> says whether the source vouches for the names it sends, so may manage the user name,
/// principal name and addresses (the display name it always may).
/// </summary>
internal sealed record IdentitySource(string Key, string Label, IdentityMapping Mapping, IdentityDefaults Defaults, string? Issuer, IdentityVouching Vouching = IdentityVouching.Always)
{
    public bool Maps(IdentityField field) => Mapping.Maps(field, Defaults);

    public bool Links(ExternalLogin link) => link.Provider == Key && (Issuer is null || link.Issuer == Issuer);

    /// <summary>Whether this source, through <paramref name="link"/>, may manage <paramref name="field"/> of the account.</summary>
    public bool Vouches(IdentityField field, ExternalLogin link) =>
        field == IdentityField.DisplayName || Vouching switch
        {
            IdentityVouching.Always => true,
            IdentityVouching.PerSignIn => link.IdentifiersVouched,
            _ => false,
        };
}

/// <summary>Whether a source vouches for names: always (the directory, presets with a login claim, trusted generic providers), per sign-in (Entra: members, not guests) or never.</summary>
internal enum IdentityVouching
{
    Always,
    PerSignIn,
    Never,
}

/// <summary>A field that comes from a source and so can't be edited in HomePort.</summary>
internal sealed record ManagedField(IdentityField Field, string SourceKey, string SourceLabel);

/// <summary>
/// The sources in the order they win when an account is linked to several: the directory first (while it's on), then
/// the single sign-on providers people can use, in sign-in button order.
/// </summary>
internal sealed record IdentitySources(IReadOnlyList<IdentitySource> All)
{
    public static async Task<IdentitySources> LoadAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var oidc = await OidcConfig.LoadAsync(store, cancellationToken);
        var sources = new List<IdentitySource>();
        if (ldap.Enabled && ldap.IsConfigured)
        {
            sources.Add(ForDirectory(ldap));
        }

        sources.AddRange(oidc.UsableProviders().Select(p => ForProvider(p.Preset, p.Settings)));
        return new IdentitySources(sources);
    }

    public static IdentitySource ForDirectory(LdapSettings ldap) =>
        new(DirectoryIdentity.Provider, ldap.Label, ldap.Attributes, ldap.AttributeDefaults, PasswordSignIn.DirectoryIssuer(ldap));

    public static IdentitySource ForProvider(OidcPreset preset, OidcProviderSettings settings) =>
        new(preset.Id, Label(preset, settings), settings.Attributes, Defaults(preset, settings), null, Vouching(preset, settings));

    /// <summary>The same rule as <see cref="OidcIdentity.IdentifiersVouched"/>, which a sign-in records on its link.</summary>
    public static IdentityVouching Vouching(OidcPreset preset, OidcProviderSettings settings) =>
        preset.IsEntra ? IdentityVouching.PerSignIn
        : preset.LoginClaim is not null || settings.TrustUsernames ? IdentityVouching.Always
        : IdentityVouching.Never;

    /// <summary>With "Use only the signed ID token" HomePort never asks Graph, whatever the preset allows.</summary>
    public static IdentityDefaults Defaults(OidcPreset preset, OidcProviderSettings settings)
    {
        var defaults = IdentityDefaults.ForProvider(preset.LoginClaim, preset.IsEntra);
        return settings.IdTokenOnly ? defaults with { CanUseGraph = false } : defaults;
    }

    /// <summary>How pages name a provider: "Microsoft Entra", "Synology", else its sign-in button name.</summary>
    public static string Label(OidcPreset preset, OidcProviderSettings settings) => preset.Id switch
    {
        OidcPresets.Entra => "Microsoft Entra",
        OidcPresets.Synology => "Synology",
        _ => preset.NameFor(settings),
    };

    public IdentitySource? Find(string key) => All.FirstOrDefault(source => source.Key == key);
}
