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
    /// <param name="noSecondStep">From SHIP, this refusal is about a missing second step.</param>
    /// <param name="started">The sign-in this browser started and this answers, or null: anybody can make up a link here.</param>
    public static async Task<OidcSignInException> ForAnswerAsync(HttpContext http, string providerId, bool noSecondStep, OidcPending? started)
    {
        string error = http.Request.Query["error"].ToString(), description = http.Request.Query["error_description"].ToString();
        var said = OidcErrors.ForLog(error, description);
        var store = http.RequestServices.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, http.RequestAborted);
        if (!config.IsUsable(providerId) || OidcPresets.Find(providerId) is not { } preset)
        {
            return new(OidcErrors.ForAuthorizeError(error, null, OidcErrors.Unnamed), said);
        }

        var provider = config.GetProvider(providerId);
        var (isShip, name) = await NameAsync(http, config, preset, provider);
        if (isShip && noSecondStep)
        {
            var setUp = await SetUpInShipAsync(http, preset, provider, name);
            return new(OidcAssurance.NoSecondStepInShip(name, canOpen: setUp is not null, linking: started?.LinkUserId is not null))
            {
                ProviderSaid = said,
                SetUp = setUp,
                SignInAgain = StartAgain(providerId, started?.ReturnUrl),
            };
        }

        return new(OidcErrors.ForAuthorizeError(error, preset.IsEntra && started is not null ? description : null, name, isShip), said);
    }

    /// <summary>A sign-in couldn't even start: the provider didn't answer, or its address is set up wrong.</summary>
    public static async Task<OidcSignInException> ForStartAsync(HttpContext http, string providerId, Exception cause, string? returnUrl)
    {
        var config = await OidcConfig.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        var (_, name) = await NameAsync(http, config, OidcPresets.Find(providerId)!, config.GetProvider(providerId));
        var problem = cause is OidcConfigurationException
            ? new OidcProblem(cause.Message)
            : new OidcProblem($"{name} can't be reached right now. Try again in a moment.", $"Check that {name} is running and that HomePort's server can reach it.");
        return new OidcProviderUnreachableException(problem, null) { SignInAgain = StartAgain(providerId, returnUrl) };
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
            SignInAgain = setUp is null ? null : StartAgain(preset.Id, returnUrl),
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
    private static string StartAgain(string providerId, string? returnUrl)
    {
        var start = OidcFlow.AuthorizePath(providerId);
        return OidcFlow.IsLocalPath(returnUrl) ? QueryHelpers.AddQueryString(start, AuthSetup.ReturnUrlParameter, returnUrl!) : start;
    }
}
