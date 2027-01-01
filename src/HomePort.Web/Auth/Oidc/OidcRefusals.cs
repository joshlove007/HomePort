using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Dock;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What people read, and where they can go from there, when a provider or HomePort itself refuses a single sign-on.</summary>
internal static class OidcRefusals
{
    // SHIP's own page for somebody's password and authenticator app.
    private const string ShipSecurityPage = "/me#authenticator";

    /// <summary>
    /// For the <c>error</c> in the address this request came in on. Its text stays off the page, also for a sign-in this
    /// browser started; only the log has it.
    /// </summary>
    /// <param name="noSecondStep">HomePort had asked the provider for a second step; from SHIP, that's what the refusal is about.</param>
    public static async Task<OidcSignInException> ForAnswerAsync(HttpContext http, string providerId, bool noSecondStep, string? returnUrl)
    {
        string error = http.Request.Query["error"].ToString(), description = http.Request.Query["error_description"].ToString();
        var said = OidcErrors.ForLog(error, description);
        var store = http.RequestServices.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, http.RequestAborted);
        if (!config.IsUsable(providerId) || OidcPresets.Find(providerId) is not { } preset)
        {
            return new(OidcErrors.ForAuthorizeError(error, description, "The identity provider"), said);
        }

        var provider = config.GetProvider(providerId);
        var (isShip, name) = await NameAsync(http, config, preset, provider);
        if (isShip && noSecondStep)
        {
            var setUp = await SetUpInShipAsync(http, preset, provider, name);
            return new(OidcAssurance.NoSecondStepInShip(name, canOpen: setUp is not null))
            {
                ProviderSaid = said,
                SetUp = setUp,
                SignInAgain = StartAgain(http, providerId, returnUrl),
            };
        }

        return new(OidcErrors.ForAuthorizeError(error, description, name, isShip), said)
        {
            // While HomePort follows SHIP it's the only other way in. Not for what's up to the person themselves.
            OffersLocalAccount = error is not ("access_denied" or "login_required" or "interaction_required" or "account_selection_required" or "consent_required") &&
                                 await ShipMode.IsOnAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted),
        };
    }

    /// <summary>A second step is required and nothing could prove one.</summary>
    public static async Task<OidcSignInException> ForSecondStepAsync(HttpContext http, OidcPreset preset, OidcProviderSettings provider, bool followsShip, string? returnUrl)
    {
        var config = await OidcConfig.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        var (isShip, name) = await NameAsync(http, config, preset, provider);
        // Only where SHIP's second step would count.
        var setUp = isShip && (followsShip || provider.TrustProviderTwoFactor) ? await SetUpInShipAsync(http, preset, provider, name) : null;
        return new(OidcAssurance.RefusalMessage(provider, name, followsShip))
        {
            SetUp = setUp,
            SignInAgain = setUp is null ? null : StartAgain(http, preset.Id, returnUrl),
        };
    }

    // SHIP set up by hand through another provider is still SHIP, as on the sign-in page.
    private static async Task<(bool IsShip, string Name)> NameAsync(HttpContext http, OidcConfig config, OidcPreset preset, OidcProviderSettings provider)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var isShip = preset.Id == OidcPresets.Ship ||
                     (await ShipMode.ProviderIdsAsync(db, http.RequestAborted)).Contains(preset.Id) ||
                     ShipSignIn.Find(config, await ShipSignIn.AddressesAsync(db, http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted)) == preset;
        return (isShip, isShip && string.IsNullOrWhiteSpace(provider.Name) ? "SHIP" : preset.NameFor(provider));
    }

    /// <summary>
    /// SHIP's security page on its saved address. Opened by itself: with "Always open SHIP inside HomePort" on, SHIP would
    /// otherwise send them back to HomePort, where they can't sign in yet.
    /// </summary>
    private static async Task<OidcPageLink?> SetUpInShipAsync(HttpContext http, OidcPreset preset, OidcProviderSettings provider, string name)
    {
        var saved = await ShipMode.AddressAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted) ?? preset.DiscoveryUrlFor(provider);
        return !string.IsNullOrWhiteSpace(saved) && ShipSignIn.Origin(saved) is { } origin
            ? new(DockRules.Standalone(origin + ShipSecurityPage), $"Set it up in {name}")
            : null;
    }

    // Straight back to the provider, and on to the page they were after.
    private static string StartAgain(HttpContext http, string providerId, string? returnUrl)
    {
        var start = OidcFlow.AuthorizePath(providerId);
        return OidcFlow.IsLocalPath(returnUrl) ? QueryHelpers.AddQueryString(start, AuthSetup.ReturnUrlParameter, returnUrl!) : start;
    }
}
