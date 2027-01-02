using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage.Widgets.Ship;
using HomePort.Web.SelfService;
using HomePort.Web.Settings;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What the SHIP setup page sends. An empty or masked <see cref="Secret"/> keeps the stored one.</summary>
internal sealed record ShipSetupRequest(string Address, string ClientId, string? Secret, bool Groups, bool LinkByUsername, bool AdminsNeedSecondStep, string? Code = null)
{
    // The generated ToString would print the secret.
    public override string ToString() => $"ShipSetupRequest {{ Address = {Address}, ClientId = {ClientId} }}";
}

/// <summary>
/// SHIP as HomePort's sign-in provider (docs/sso.md, "Sign in with SHIP"): where SHIP is, which provider is set up for
/// it, and setting it up from SHIP's address. The <c>ship</c> preset is used for new setups; a provider an admin already
/// pointed at SHIP by hand (usually the generic one) is recognised and kept as it is, so its links and redirect URI work.
/// </summary>
internal static class ShipSignIn
{
    public const string SuggestedClientId = "homeport";

    public const string Logo = "icons/ship.svg";

    /// <summary>For the setup page, which has no file field (<see cref="CredentialBindings.ReenterFile"/>).</summary>
    public const string SecretFileMoved =
        "SHIP's client secret is read from a file, set for SHIP's old address. Enter the client secret here, or clear the file on SHIP's page under " +
        "Admin > Single sign-on, then run this setup.";

    private const string DiscoveryPath = "/.well-known/openid-configuration";

    /// <summary>SHIP's addresses as HomePort knows them, the ones people's browsers use first.</summary>
    public static async Task<IReadOnlyList<string>> AddressesAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        var portal = (await settings.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken)).PasswordPortal;
        var widget = await settings.GetAsync<ShipSettings>(ShipSettings.Section, cancellationToken);
        var docked = await ShipAdmin.DockedUrlAsync(db, settings, cancellationToken);
        var portalIsShip = IsShipName(portal.Name) || (portal.Forgot, portal.Change, portal.Register) == ("/forgot", "/password", "/register");
        return
        [
            .. new[] { portalIsShip ? portal.Url : null, docked, widget.LinkUrl, widget.Url }
                .Where(address => !string.IsNullOrWhiteSpace(address))
                .Select(address => address!.Trim()),
        ];
    }

    /// <summary>The address to fill in: the first one sign-in can use (https, or http on this computer).</summary>
    public static string Suggest(IEnumerable<string> addresses) =>
        addresses.Select(Origin).FirstOrDefault(origin => origin is not null && OidcHttp.IsSecureUrl(origin)) ?? string.Empty;

    /// <summary>
    /// The origin of what an admin typed or pasted (an address, a host name or a discovery URL), which is what SHIP's
    /// issuer is; null when it isn't an http(s) address.
    /// </summary>
    public static string? Origin(string? address)
    {
        var text = address?.Trim() ?? string.Empty;
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
    }

    public static string DiscoveryUrl(string origin) => origin + DiscoveryPath;

    /// <summary>
    /// The provider SHIP sign-in goes through, or null: the <c>ship</c> preset or another provider pointing at SHIP, once
    /// it has a client ID, one that's switched on first.
    /// </summary>
    public static OidcPreset? Find(OidcConfig config, IReadOnlyList<string> addresses) =>
        OidcPresets.All
            .Select(preset => (Preset: preset, Settings: config.GetProvider(preset.Id)))
            .Where(p => !string.IsNullOrWhiteSpace(p.Settings.ClientId) && p.Preset.DiscoveryUrlFor(p.Settings) is not null)
            .Where(p => p.Preset.Id == OidcPresets.Ship ||
                        (!p.Preset.IsEntra && p.Preset.Id != "google" && PointsAtShip(p.Settings, p.Preset.DiscoveryUrlFor(p.Settings), addresses)))
            .OrderByDescending(p => p.Settings.Enabled)
            .Select(p => p.Preset)
            .FirstOrDefault();

    /// <summary>Whether <paramref name="preset"/> is what SHIP sign-in goes through: the <c>ship</c> preset, or the one <see cref="Find"/> finds.</summary>
    public static async Task<bool> IsShipAsync(IServiceProvider services, OidcPreset preset, CancellationToken cancellationToken)
    {
        if (preset.Id == OidcPresets.Ship)
        {
            return true;
        }

        var store = services.GetRequiredService<SettingsStore>();
        return Find(await OidcConfig.LoadAsync(store, cancellationToken), await AddressesAsync(services.GetRequiredService<HomePortDb>(), store, cancellationToken)) == preset;
    }

    /// <summary>SHIP's address as sign-in uses it, or null when nobody can sign in with SHIP.</summary>
    public static async Task<string?> SignInAddressAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        return Find(config, await AddressesAsync(services.GetRequiredService<HomePortDb>(), store, cancellationToken)) is { } ship && config.IsUsable(ship.Id) &&
               ship.DiscoveryUrlFor(config.GetProvider(ship.Id)) is { } discovery
            ? Origin(discovery)
            : null;
    }

    /// <summary>As below, or one that Connect SHIP set up for the SHIP it still points at.</summary>
    internal static bool PointsAtShip(OidcProviderSettings provider, string? discoveryUrl, IEnumerable<string> addresses) =>
        (provider.ConnectedShip is { } ship && PointsAtShip(string.Empty, discoveryUrl, [ship])) || PointsAtShip(provider.Name, discoveryUrl, addresses);

    /// <summary>
    /// A provider that's called SHIP, or whose discovery document is where SHIP serves it on one of SHIP's addresses (the
    /// host and port must match, so another app on the same host isn't taken for SHIP).
    /// </summary>
    internal static bool PointsAtShip(string name, string? discoveryUrl, IEnumerable<string> addresses) =>
        IsShipName(name) ||
        (Uri.TryCreate(discoveryUrl, UriKind.Absolute, out var discovery) && discovery.AbsolutePath == DiscoveryPath &&
         addresses.Any(address => Uri.TryCreate(Origin(address), UriKind.Absolute, out var ship) &&
                                  ship.Authority.Equals(discovery.Authority, StringComparison.OrdinalIgnoreCase)));

    // "SHIP", or a name that starts with it ("SHIP sign-in").
    private static bool IsShipName(string? name) =>
        name?.Trim() is { } trimmed && (trimmed.Equals("SHIP", StringComparison.OrdinalIgnoreCase) ||
                                        trimmed.StartsWith("SHIP ", StringComparison.OrdinalIgnoreCase));

    /// <summary>Why SHIP at <paramref name="origin"/> can't be used for sign-in yet, or null when it can.</summary>
    public static async Task<string?> CheckAsync(
        OidcHttp oidc, string origin, CancellationToken cancellationToken, Func<string, CancellationToken, Task<OidcDiscovery?>>? read = null)
    {
        if (!OidcHttp.IsSecureUrl(origin))
        {
            return $"SHIP sign-in needs an https address {OidcHttp.HttpsOnly}.";
        }

        OidcDiscovery discovery;
        try
        {
            discovery = await oidc.GetDiscoveryAsync(DiscoveryUrl(origin), fresh: true, cancellationToken, read: read);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return $"SHIP's sign-in provider is off. In SHIP, open Settings, Apps (sign in with SHIP) and set the issuer to {origin}. " +
                   "It needs the SHIP broker, so it isn't available in direct LDAP mode.";
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            return "SHIP can't reach its broker right now. Try again in a minute.";
        }
        catch (OidcConfigurationException exception)
        {
            return exception.Message;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException ||
                                          (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return $"HomePort couldn't read {DiscoveryUrl(origin)}. Check the address, and that HomePort's server can reach it.";
        }

        return discovery.MissingField() is { } missing ? $"SHIP's discovery document is missing {missing}."
            : discovery.Issuer != origin ? $"SHIP says its address is {discovery.Issuer}. Use that address."
            : null;
    }

    /// <summary>The settings as <see cref="SaveAsync"/> leaves them, as far as they decide who gets which group (<see cref="OidcAdminRights"/>).</summary>
    public static OidcConfig After(OidcConfig config, ShipSetupRequest request, OidcProviderSettings? loaded = null)
    {
        var (global, stored) = (FormSnapshot.Copy(config.Global), config.GetProvider(OidcPresets.Ship));
        global.Enabled = true;
        return (config with { Global = global }).With(OidcPresets.Ship, OidcAdminRights.AsSaved(Ship, stored, Submitted(stored, request), config.Global, loaded));
    }

    private static OidcPreset Ship => OidcPresets.Find(OidcPresets.Ship)!;

    /// <summary>What <see cref="SaveAsync"/> would switch off with this address and client (<see cref="OidcAdminRights.ForgetTrust"/>), for the page to say first.</summary>
    public static IReadOnlyList<string> WouldForget(OidcProviderSettings stored, ShipSetupRequest request) =>
        Origin(request.Address) is null || request.ClientId.Trim().Length == 0 ? [] : OidcAdminRights.WouldForget(Ship, stored, Submitted(stored, request));

    /// <summary>The provider's settings as this page saves them over <paramref name="stored"/>: what it doesn't ask about is kept.</summary>
    private static OidcProviderSettings Submitted(OidcProviderSettings stored, ShipSetupRequest request)
    {
        var provider = FormSnapshot.Copy(stored);
        // A first setup: what the suite's sign-in profile asks for.
        if (provider.TwoFactorAcr.Length == 0)
        {
            provider.TwoFactorAcr = ShipDirectory.ShipMode.SecondStepAcr;
        }

        provider.TwoFactor = !request.AdminsNeedSecondStep ? OidcProviderSettings.TwoFactorNone
            : provider.TwoFactor == OidcProviderSettings.TwoFactorEveryone ? provider.TwoFactor
            : OidcProviderSettings.TwoFactorAdmins;
        provider.Enabled = true;
        provider.ClientId = request.ClientId.Trim();
        provider.DiscoveryUrl = Origin(request.Address) is { } origin ? DiscoveryUrl(origin) : provider.DiscoveryUrl;
        provider.ClientAuth = OidcProviderSettings.AuthSecret;
        provider.Scopes = ScopesFor(request);
        provider.TrustUsernames = request.LinkByUsername;
        if (Typed(request).Length > 0)
        {
            // A secret file would win over the one just typed.
            provider.ClientSecretFile = string.Empty;
        }

        return provider;
    }

    private static string Typed(ShipSetupRequest request) => SecretStore.IsMasked(request.Secret) ? string.Empty : request.Secret?.Trim() ?? string.Empty;

    private static List<string> ScopesFor(ShipSetupRequest request) =>
        request.Groups ? ["openid", "profile", "email", "groups"] : ["openid", "profile", "email"];

    /// <summary>
    /// Sets up (or updates) the <c>ship</c> provider and turns single sign-on on, or returns why not. Admins only; SHIP
    /// must answer first. Settings this page doesn't ask about are kept.
    /// </summary>
    public static async Task<string?> SaveAsync(IServiceScopeFactory scopes, CurrentUser caller, ShipSetupRequest request, CancellationToken cancellationToken, Confirmation? confirmation = null,
        Action<IReadOnlyList<string>>? forgotten = null, OidcProviderSettings? loaded = null, RightsQuestion? agreed = null)
    {
        if (!await OidcAdminActions.IsAdminAsync(scopes, caller, cancellationToken))
        {
            return OidcAdminActions.AdminOnly;
        }

        if (Origin(request.Address) is not { } origin)
        {
            return "Enter SHIP's address, for example https://ship.example.com.";
        }

        if (request.ClientId.Trim().Length == 0)
        {
            return "Enter the client ID you gave HomePort in SHIP.";
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<SettingsStore>();
        var addresses = await AddressesAsync(services.GetRequiredService<HomePortDb>(), store, cancellationToken);
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        if (config.Global.Damaged)
        {
            return "The stored single sign-on settings can't be read. Save them again on Admin > Single sign-on first.";
        }

        if (Find(config, [.. addresses, origin]) is { } other && other.Id != OidcPresets.Ship)
        {
            return $"SHIP sign-in is already set up through {other.NameFor(config.GetProvider(other.Id))}. Manage it there.";
        }

        var provider = config.GetProvider(OidcPresets.Ship);
        if (provider.Damaged)
        {
            // This page doesn't show everything a repair decides, such as the pinned keys.
            return "The stored SHIP sign-in settings can't be read. Check and save them on SHIP's page under Admin > Single sign-on first.";
        }

        var secrets = services.GetRequiredService<SecretStore>();
        var typed = Typed(request);
        if (typed.Length == 0 && provider.ClientSecretFile.Trim().Length == 0 &&
            !await secrets.ExistsAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), cancellationToken))
        {
            return "Enter the client secret SHIP showed when you made it.";
        }

        if (await CheckAsync(services.GetRequiredService<OidcHttp>(), origin, cancellationToken) is { } problem)
        {
            return problem;
        }

        confirmation ??= new Confirmation(request.Code);
        if (await OidcAdminActions.SaveProviderAsync(
                scopes, caller, OidcPresets.Ship, Submitted(provider, request), typed.Length > 0 ? typed : SecretStore.Masked, confirmation, cancellationToken, forgotten, loaded, agreed, turnOn: true) is { } refused)
        {
            // There's no file field here to clear.
            return refused == CredentialBindings.ReenterFile("client secret") ? SecretFileMoved : refused;
        }

        return null;
    }
}
