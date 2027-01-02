using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Global OIDC settings, section <c>oidc</c> (docs/spec/auth-and-sso.md §6.1). Section and property names are the ones
/// the Organizr importer writes (docs/import.md), so an imported install works as it is. Client secrets are not in here:
/// they live in <see cref="SecretStore"/> as <c>oidc.&lt;provider&gt;.clientSecret</c>.
/// </summary>
internal sealed class OidcSettings : ReadableWhenDamaged
{
    public const string Section = "oidc";

    public const string ModeFirst = "first";
    public const string ModeHighest = "highest_privilege";
    public const string ModeLowest = "lowest_privilege";

    /// <summary>Master switch: no provider works while this is off.</summary>
    public bool Enabled { get; set; }

    public bool AutoRedirect { get; set; }

    public string AutoRedirectProvider { get; set; } = string.Empty;

    /// <summary>Kept from Organizr, which stores it but never uses it.</summary>
    public string AutoRedirectLogoutUrl { get; set; } = string.Empty;

    public bool AutoCreateUsers { get; set; } = true;

    /// <summary>Link a first SSO sign-in to an existing user with the same email (never for admins).</summary>
    public bool LinkExistingUsers { get; set; } = true;

    /// <summary>Group for users no mapping matched; null means the group flagged default.</summary>
    public int? DefaultGroupId { get; set; } = GroupLevels.User;

    /// <summary>The claim that lists someone's groups, unless a provider overrides it.</summary>
    public string GroupClaim { get; set; } = "groups";

    /// <summary>Identity provider group (name or id) to HomePort group id. Keys compare case-insensitively.</summary>
    public Dictionary<string, int>? GroupMappings { get; set; } = [];

    /// <summary><see cref="ModeFirst"/>, <see cref="ModeHighest"/> or <see cref="ModeLowest"/>.</summary>
    [Decides]
    public string GroupMappingMode { get; set; } = ModeFirst;

    public bool UpdateGroupsOnLogin { get; set; }

    /// <summary>
    /// What's stored doesn't say whether it's on. From the config API, which saves only what it was given, that's off. But
    /// nobody is linked to a provider then, so for somebody who is, it can't be told (<see cref="StepUp"/>).
    /// </summary>
    [JsonIgnore]
    public bool EnabledUnknown => _enabledUnknown;

    private bool _enabledUnknown;

    protected override bool IsWhole(JsonElement stored)
    {
        _enabledUnknown = !Has(stored, nameof(Enabled));
        return true;
    }

    protected override void BeStrict() => (AutoCreateUsers, LinkExistingUsers, GroupMappingMode) = (false, false, ModeLowest);

    protected override void StayStrict(IReadOnlySet<string> missing)
    {
        // Nobody knows then which group people should get.
        if (missing.Contains(nameof(DefaultGroupId)) || missing.Contains(nameof(GroupMappings)))
        {
            (AutoCreateUsers, UpdateGroupsOnLogin) = (false, false);
        }

        // Nor whom a mapping kept out of the default group.
        if (missing.Contains(nameof(GroupMappings)) || IsLost(nameof(GroupClaim)))
        {
            DefaultGroupId = Admin.SettingsRepair.WithoutAdmins(DefaultGroupId);
        }

        // A provider can update the groups by these whatever is chosen here, so it waits until an Admin has looked at them.
        Enabled &= !IsLost(nameof(DefaultGroupId)) && !IsLost(nameof(GroupMappings)) && !IsLost(nameof(GroupClaim)) &&
            !IsLost(nameof(GroupMappingMode)) && !IsLost(nameof(UpdateGroupsOnLogin));
    }
}

/// <summary>One provider's settings, section <c>oidc.&lt;provider&gt;</c> (<c>oidc.entra</c>, <c>oidc.synology</c>, ...).</summary>
internal sealed class OidcProviderSettings : ReadableWhenDamaged
{
    public const string UpdateGlobal = "global";
    public const string UpdateOn = "on";
    public const string UpdateOff = "off";

    public const string AuthSecret = "secret";
    public const string AuthCertificate = "certificate";
    public const string AuthNone = "none";
    public const string AuthNotChosen = "";

    public bool Enabled { get; set; }

    /// <summary>Shown on the sign-in button. Empty uses the preset's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Entra only: tenant id or primary domain, used to build the discovery URL when <see cref="DiscoveryUrl"/> is empty.</summary>
    public string TenantId { get; set; } = string.Empty;

    [Decides]
    public string ClientId { get; set; } = string.Empty;

    /// <summary>When the client secret expires, <c>YYYY-MM-DD</c> or empty, as Organizr stores it. Admins are warned 30 days before.</summary>
    public string ClientSecretExpires { get; set; } = string.Empty;

    public string DiscoveryUrl { get; set; } = string.Empty;

    /// <summary>Empty uses the preset's scopes.</summary>
    public List<string> Scopes { get; set; } = [];

    /// <summary>Overrides the global group claim when set.</summary>
    public string GroupClaim { get; set; } = string.Empty;

    /// <summary>When empty, the global mappings apply.</summary>
    public Dictionary<string, int>? GroupMappings { get; set; } = [];

    /// <summary>
    /// HomePort's own: mapped groups (the provider's or the shared mappings') that count for nothing here until an Admin
    /// allows each after seeing who it makes an Admin or Co-Admin (<see cref="HeldMappings"/>). Connecting SHIP fills it.
    /// Somebody in one of them keeps the level they have, and a new account gets what their other groups give. A stored
    /// <c>null</c> can't be read: nobody could tell what waited.
    /// </summary>
    public List<string> HeldGroups { get; set => field = value ?? []; } = [];

    /// <summary>
    /// HomePort's own: the address <see cref="HeldGroups"/> were held for (<see cref="OidcAdminRights.AddressText"/>). At any
    /// other, the ordinary question about Admin rights decides, and its yes lets go of those it names (<see cref="OidcAdminRights.LetGo"/>).
    /// </summary>
    public string? HeldFor { get; set; }

    /// <summary>
    /// HomePort's own: the SHIP that Connect SHIP set this provider up for, so it's known as SHIP without a docked tab or a name that
    /// says so (<see cref="ShipSignIn.Find"/>). It says nothing once <see cref="DiscoveryUrl"/> is somewhere else.
    /// </summary>
    public string? ConnectedShip { get; set; }

    /// <summary><see cref="UpdateGlobal"/>, <see cref="UpdateOn"/> or <see cref="UpdateOff"/>.</summary>
    [Decides]
    public string UpdateGroupsOnLogin { get; set; } = UpdateGlobal;

    /// <summary>
    /// HomePort's own, for generic providers only: trust their <c>preferred_username</c>/<c>username</c> to link existing
    /// accounts by name, and their email when they don't say whether it's verified. Off unless an admin turns it on.
    /// </summary>
    public bool TrustUsernames { get; set; }

    /// <summary>
    /// HomePort's own: let this provider link Admin and Co-Admin accounts at their first sign-in, matched like any other
    /// account, even ones already using another provider. Off unless an admin turns it on: whoever controls a matching
    /// account at the provider then gets that admin account.
    /// </summary>
    public bool LinkAdmins { get; set; }

    /// <summary>
    /// HomePort's own: how it proves itself at the token endpoint, <see cref="AuthSecret"/> (a confidential client),
    /// <see cref="AuthNone"/> (a public client that proves itself with PKCE alone and never sends a secret) or, for
    /// Entra, <see cref="AuthCertificate"/>. Only an Admin chooses it, on the provider's page. Empty until then (an
    /// imported provider, say): sign-in sends the client secret if there is one, and none otherwise. The
    /// last-way-to-sign-in check only counts such a provider's links while its secret is readable, as for
    /// <see cref="AuthSecret"/>: without one, whether the provider lets HomePort in depends on how the client is
    /// registered there. Only <see cref="AuthNone"/> counts without a secret.
    /// </summary>
    public string ClientAuth { get; set; } = AuthNotChosen;

    /// <summary>HomePort's own: a <c>file:/run/secrets/...</c> reference to read the client secret from instead of storing it.</summary>
    public string ClientSecretFile { get; set; } = string.Empty;

    /// <summary>HomePort's own: which claims fill an account's name, principal name and addresses.</summary>
    public HomePort.Web.Users.Identity.IdentityMapping Attributes { get; set; } = new();

    /// <summary>
    /// HomePort's own: RFC 7638 SHA-256 thumbprints (base64url) of the provider's signing keys HomePort accepts. Empty
    /// accepts any key the provider publishes; otherwise a token signed by a key not on the list is refused, even when the
    /// provider's key list names it.
    /// </summary>
    public List<string> PinnedKeys { get; set; } = [];

    /// <summary>
    /// HomePort's own, Microsoft Entra only: everything about the person comes from the signed ID token, and Microsoft
    /// Graph is never asked (no group overage lookup, no <c>otherMails</c>). A sign-in whose token says the person is in
    /// too many groups to list is refused, since their groups can't be known.
    /// </summary>
    public bool IdTokenOnly { get; set; }

    /// <summary>HomePort's own: who must have done a second step at this provider, <see cref="TwoFactorNone"/>, <see cref="TwoFactorAdmins"/> or <see cref="TwoFactorEveryone"/>.</summary>
    [Decides]
    public string TwoFactor { get; set; } = TwoFactorNone;

    /// <summary>
    /// HomePort's own: a second step the provider reports (<c>amr</c> or <see cref="TwoFactorAcr"/>) counts, and HomePort
    /// doesn't ask for its own code. Off: only HomePort's own code counts, and people who set one up are always asked for it.
    /// </summary>
    public bool TrustProviderTwoFactor { get; set; } = true;

    /// <summary>HomePort's own: an <c>acr</c> value that means a second step was done; also asked for (<c>acr_values</c>) when a sign-in came back without one.</summary>
    public string TwoFactorAcr { get; set; } = string.Empty;

    /// <summary>
    /// HomePort's own: signing out of HomePort also signs out at the provider (its <c>end_session_endpoint</c>). SHIP's is
    /// on until an Admin chooses otherwise, so ask <see cref="SignsOutAtProvider"/>.
    /// </summary>
    public bool SignOutAtProvider { get; set; }

    /// <summary>HomePort's own: an Admin used the <see cref="SignOutAtProvider"/> switch, so off means off for SHIP too.</summary>
    public bool SignOutChosen { get; set; }

    /// <summary>
    /// HomePort's own: accept OpenID Connect Back-Channel Logout requests from the provider. SHIP's are accepted until an
    /// Admin chooses otherwise, so ask <see cref="AcceptsBackChannelLogout"/>.
    /// </summary>
    public bool BackChannelLogout { get; set; }

    /// <summary>HomePort's own: an Admin used the <see cref="BackChannelLogout"/> switch.</summary>
    public bool BackChannelChosen { get; set; }

    /// <summary>HomePort's own: accept front-channel logout requests (the provider loads a HomePort address in a hidden frame).</summary>
    public bool FrontChannelLogout { get; set; }

    /// <summary>HomePort's own: ask the provider again (<c>prompt=none</c>) after this many hours; 0 is off.</summary>
    public int RecheckHours { get; set; }

    /// <summary>HomePort's own: when the address, tenant or client last changed (<see cref="OidcConnection"/>). Nobody chooses it; null when it isn't known.</summary>
    public DateTime? ConnectionChanged { get; set; }

    /// <summary>
    /// HomePort's own: Connect SHIP got the stored client secret, which was written then
    /// (<see cref="Connect.ConnectedSecrets"/>). Null for one somebody entered. Nobody chooses it.
    /// </summary>
    public DateTime? SecretConnected { get; set; }

    public const string TwoFactorNone = "none";
    public const string TwoFactorAdmins = "admins";
    public const string TwoFactorEveryone = "everyone";

    /// <summary>The longest re-check interval accepted, a year.</summary>
    public const int MaxRecheckHours = 24 * 365;

    /// <summary>As <see cref="OidcSettings.EnabledUnknown"/>.</summary>
    [JsonIgnore]
    public bool EnabledUnknown => _enabledUnknown;

    private bool _enabledUnknown;

    protected override bool IsWhole(JsonElement stored)
    {
        _enabledUnknown = !Has(stored, nameof(Enabled));
        return KnowsTwoFactor;
    }

    private bool KnowsTwoFactor => TwoFactor is TwoFactorNone or TwoFactorAdmins or TwoFactorEveryone;

    // So the question before a repair names what would stop waiting, as the save itself does.
    protected override void KeepHeld(ReadableWhenDamaged left)
    {
        if (left is OidcProviderSettings settings)
        {
            (HeldGroups, HeldFor) = (settings.HeldGroups, settings.HeldFor);
        }
    }

    // 0 hours never checks again.
    protected override void BeStrict() => (TwoFactor, TrustProviderTwoFactor, RecheckHours) = (TwoFactorEveryone, false, 24);

    protected override void StayStrict(IReadOnlySet<string> missing)
    {
        if (!KnowsTwoFactor)
        {
            NotKnown(nameof(TwoFactor));
        }

        if (!KnowsTwoFactor || missing.Contains(nameof(TwoFactor)))
        {
            (TwoFactor, TrustProviderTwoFactor) = (TwoFactorEveryone, false);
        }

        // What an Admin trusted was the provider at that address.
        if (TargetLost)
        {
            (TrustProviderTwoFactor, TwoFactorAcr, LinkAdmins, TrustUsernames) = (false, string.Empty, false, false);
        }

        // No pinned keys means any key and no groups means the ones for all providers, and nobody can tell which were there. Nearly
        // all of the rest decides who gets in, as what, or how often that's checked, and empty often allows more there too.
        Enabled &= !missing.Contains(nameof(PinnedKeys)) && !missing.Contains(nameof(GroupMappings)) &&
            Lost!.All(name => name.Equals(nameof(Name), StringComparison.OrdinalIgnoreCase) || name.Equals(nameof(ClientSecretExpires), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The address, tenant or client can't be read, so nobody can tell whether another one is the same provider.</summary>
    [JsonIgnore]
    public bool TargetLost => Damaged && (Lost is null || IsLost(nameof(DiscoveryUrl)) || IsLost(nameof(TenantId)) || IsLost(nameof(ClientId)));

    [JsonIgnore]
    public bool UsesCertificate => ClientAuth == AuthCertificate;

    /// <summary>Whether sessions keep the ID token (encrypted) for <c>id_token_hint</c>: to sign out there, or to re-check.</summary>
    public bool KeepsIdTokenHint(bool isShip) => SignsOutAtProvider(isShip) || RecheckHours > 0;

    /// <summary>Whether signing out of HomePort signs out here too. <paramref name="isShip"/> is <see cref="ShipSignIn.IsShipAsync"/>.</summary>
    public bool SignsOutAtProvider(bool isShip) => SignOutAtProvider || (isShip && !SignOutChosen);

    /// <summary>Whether this provider's signed logout requests are taken.</summary>
    public bool AcceptsBackChannelLogout(bool isShip) => BackChannelLogout || (isShip && !BackChannelChosen);

    [JsonIgnore]
    public bool IsPublicClient => ClientAuth == AuthNone;

    [JsonIgnore]
    public bool ClientAuthChosen => !string.IsNullOrEmpty(ClientAuth);

    [JsonIgnore]
    public DateOnly? ClientSecretExpiryDate =>
        DateOnly.TryParseExact(ClientSecretExpires.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    public static string SectionFor(string providerId) => $"{OidcSettings.Section}.{providerId}";

    public static string SecretName(string providerId) => IdentityProtectionNames.HomePort.ClientSecret(SectionFor(providerId));

    /// <summary>The mappings that are set up for this provider, as they're looked up: its own, else the shared ones. Held ones too (<see cref="Holds"/>).</summary>
    public Dictionary<string, int> MappingTable(OidcSettings global) => GroupMapper.Table(GroupMappings is { Count: > 0 } own ? own : global.GroupMappings ?? []);

    /// <summary>Whether the mapping for <paramref name="key"/> waits for an Admin (<see cref="HeldGroups"/>).</summary>
    public bool Holds(string key) => HeldGroups.Contains(key, StringComparer.OrdinalIgnoreCase);

    public bool ShouldUpdateGroups(OidcSettings global) => UpdateGroupsOnLogin switch
    {
        UpdateOn => true,
        UpdateGlobal => global.UpdateGroupsOnLogin,
        // Nobody chose. Any other word is one HomePort doesn't know, and that moves nobody to another group.
        _ when string.IsNullOrWhiteSpace(UpdateGroupsOnLogin) => global.UpdateGroupsOnLogin,
        _ => false,
    };
}

/// <summary>The parts of the sign-in page's section <c>signin</c> OIDC reads. The sign-in page owns and saves that section.</summary>
internal sealed class OidcSignInPageSettings : ReadableWhenDamaged
{
    public const string Section = "signin";

    public const string LayoutClassic = "classic";
    public const string LayoutSsoFirst = "sso_first";
    public const string LayoutSsoOnly = "sso_only";

    /// <summary><see cref="LayoutClassic"/>, <see cref="LayoutSsoFirst"/> or <see cref="LayoutSsoOnly"/>. The default is the sign-in page's own (<c>SigninSettings</c>).</summary>
    public string Layout { get; set; } = LayoutSsoFirst;

    /// <summary>How long an SSO session lasts.</summary>
    public int RememberMeDays { get; set; } = 7;

    [JsonIgnore]
    public TimeSpan SessionLifetime => TimeSpan.FromDays(Math.Clamp(RememberMeDays, 1, 365));

    protected override void BeStrict() => Layout = LayoutClassic;
}

/// <summary>The global OIDC settings and every known provider's, read together.</summary>
internal sealed record OidcConfig(OidcSettings Global, IReadOnlyDictionary<string, OidcProviderSettings> Providers)
{
    private static readonly string[] Sections = [OidcSettings.Section, .. OidcPresets.All.Select(preset => OidcProviderSettings.SectionFor(preset.Id))];

    public static async Task<OidcConfig> LoadAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var read = await store.ReadTogetherAsync(Sections, cancellationToken);
        return new OidcConfig(read.Get<OidcSettings>(OidcSettings.Section),
            OidcPresets.All.ToDictionary(preset => preset.Id, preset => read.Get<OidcProviderSettings>(OidcProviderSettings.SectionFor(preset.Id))));
    }

    /// <summary>The same with one provider's settings replaced.</summary>
    public OidcConfig With(string providerId, OidcProviderSettings provider) =>
        this with { Providers = new Dictionary<string, OidcProviderSettings>(Providers) { [providerId] = provider } };

    public OidcProviderSettings GetProvider(string providerId) =>
        Providers.TryGetValue(providerId, out var provider) ? provider : new OidcProviderSettings();

    /// <summary>Providers people can sign in with right now, in button order.</summary>
    public IEnumerable<(OidcPreset Preset, OidcProviderSettings Settings)> UsableProviders() =>
        Global.Enabled
            ? OidcPresets.All.Select(preset => (preset, GetProvider(preset.Id))).Where(p => p.Item2.Enabled)
            : [];

    public bool IsUsable(string providerId) =>
        Global.Enabled && OidcPresets.Find(providerId) is not null && GetProvider(providerId.ToLowerInvariant()).Enabled;
}
