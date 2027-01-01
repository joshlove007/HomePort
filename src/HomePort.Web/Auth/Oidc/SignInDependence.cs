using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin.Oidc;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Which providers people are sent to, and whether anybody can sign in with them: the one the sign-in page goes straight to,
/// the SHIP that HomePort follows, and all of them together while the page offers nothing but single sign-on. A change that
/// stops one is refused (<see cref="Problem"/>), on the pages and in the APIs alike. It judges what HomePort itself has and
/// never asks a provider. Null: nobody is sent there.
/// </summary>
internal sealed record SignInDependence(SignInDependence.Target? Redirect, SignInDependence.Target? Ship, SignInDependence.Target? Only)
{
    /// <param name="Name">As on the admin pages.</param>
    /// <param name="Works">Whether anybody can sign in with it. Null: HomePort can't tell.</param>
    /// <param name="NeedsSecret">Only its client secret is missing.</param>
    internal sealed record Target(string Id, string Name, bool? Works, bool NeedsSecret);

    /// <summary>As saved now, also in the middle of a write transaction.</summary>
    /// <param name="files">A secret file nobody read counts as <see cref="SecretFiles.UnknownCounts"/> says.</param>
    /// <param name="named">Whether whoever hears about it may see what the providers are called here. Otherwise it's the default name.</param>
    public static async Task<SignInDependence> LoadAsync(IServiceProvider services, SecretFiles files, bool named, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);

        // With single sign-on switched off altogether the sign-in page shows its form as usual.
        var redirect = config.Global is { Enabled: true, AutoRedirect: true } && config.Global.AutoRedirectProvider?.Trim() is { Length: > 0 } id
            ? await TargetAsync(id)
            : null;

        if (await ShipMode.IsOnAsync(db, cancellationToken))
        {
            // The sign-in page goes on to that SHIP only, whatever else is chosen (SignIn.razor).
            redirect = redirect is not null && redirect.Id == await ShipMode.ProviderIdAsync(db, cancellationToken) ? redirect : null;
            var works = await ShipMode.AddressProblemAsync(db, cancellationToken) is null;
            var provider = (await ShipMode.ProviderIdsAsync(db, cancellationToken)).FirstOrDefault(config.IsUsable);
            return new(redirect, works && provider is not null ? await TargetAsync(provider) : new(OidcPresets.Ship, "SHIP", false, false), null);
        }

        // Without a provider that's on, the page shows the form whatever its layout says.
        Target? only = null;
        var usable = config.UsableProviders().ToList();
        if (usable.Count > 0 && (await store.GetAsync<OidcSignInPageSettings>(OidcSignInPageSettings.Section, cancellationToken)).Layout == OidcSignInPageSettings.LayoutSsoOnly)
        {
            only = new(string.Empty, "single sign-on", false, false);
            foreach (var (preset, _) in usable)
            {
                // The first that works, else the first HomePort can't tell about.
                var target = await TargetAsync(preset.Id);
                if (target.Works == true)
                {
                    return new(redirect, null, target);
                }

                only = only.Works is false && target.Works is null ? target : only;
            }
        }

        return new(redirect, null, only);

        async Task<Target> TargetAsync(string providerId)
        {
            if (OidcPresets.Find(providerId) is not { } preset)
            {
                return new(providerId, named ? providerId : "a provider HomePort doesn't know", false, false);
            }

            var provider = config.GetProvider(preset.Id);
            var name = OidcAdmin.AdminName(preset, named ? provider : new());
            if (!config.IsUsable(preset.Id) || OidcAdmin.Missing(preset, provider).Count > 0 || !OidcHttp.IsSecureUrl(preset.DiscoveryUrlFor(provider)))
            {
                return new(preset.Id, name, false, false);
            }

            // Without a secret nobody knows about one that no Admin said anything about: it may be a public client. Naming a file says that it has one.
            var proves = await SignInMethods.ProvesItselfAsync(preset, provider, services.GetService<EntraCertificate>(), services.GetRequiredService<SecretStore>(), files, cancellationToken);
            return new(preset.Id, name, proves ? true : provider.ClientAuthChosen || !string.IsNullOrWhiteSpace(provider.ClientSecretFile) ? false : null, !proves && !provider.UsesCertificate);
        }
    }

    /// <summary>Why a change from <paramref name="before"/> to <paramref name="after"/> isn't saved, or null. What didn't work already stays everybody's own.</summary>
    public static AdminError? Problem(SignInDependence before, SignInDependence after) =>
        after.Redirect is { } redirect && Stopped(before.Redirect?.Id == redirect.Id ? before.Redirect.Works : null, redirect.Works)
            ? Refused("signin.redirect-depends", $"the sign-in page goes straight to {redirect.Name}, and nobody could sign in with it after this. " +
                "First turn that off or choose another provider, under Admin > Single sign-on." + Public(redirect))
        : after.Ship is { } ship && Stopped(before.Ship?.Works, ship.Works)
            ? Refused("signin.ship-depends", "HomePort takes its people from SHIP, and they couldn't sign in with it after this. " +
                "First stop following SHIP, under Admin > Single sign-on > Users and groups from SHIP." + Public(ship))
        : after.Only is { } only && Stopped(before.Only?.Works, only.Works)
            ? Refused("signin.only-sso-depends", "the sign-in page only offers single sign-on, and " +
                (only.Works is null ? $"HomePort can't tell whether anybody could sign in with {only.Name} after this. " : "nobody could sign in with any provider after this. ") +
                "First set up another provider, or choose another layout under Admin > Sign-in." + Public(only))
        : null;

    // It can't be used now, and it wasn't like that already. One nobody knows about only counts as stopped when it had a secret before.
    private static bool Stopped(bool? worked, bool? works) => works is false ? worked is not false : works is null && worked is true;

    private static string Public(Target provider) =>
        provider.NeedsSecret ? $" If {provider.Name} needs no client secret, choose the public client for it on its page." : string.Empty;

    private static AdminError Refused(string code, string why) => new(StatusCodes.Status409Conflict, "Not saved: " + why, Code: code);
}
