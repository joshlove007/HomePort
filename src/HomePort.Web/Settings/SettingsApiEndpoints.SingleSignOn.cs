using System.ComponentModel;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin.Oidc;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Settings;

/// <summary>Single sign-on: who may use it and with which rights, and each provider. The same rules as the rest of how people sign in.</summary>
internal static partial class SettingsApiEndpoints
{
    internal class SingleSignOnArea
    {
        /// <summary>No provider works while this is off.</summary>
        public bool Enabled { get; set; }

        /// <summary>Go straight to one provider instead of showing the sign-in page.</summary>
        public bool AutoRedirect { get; set; }

        /// <summary>That provider's id, for example <c>entra</c>.</summary>
        public string? AutoRedirectProvider { get; set; }

        /// <summary>Make an account for people who don't have one.</summary>
        public bool AutoCreateUsers { get; set; }

        /// <summary>Link people who do have one, by their email or user name.</summary>
        public bool LinkExistingUsers { get; set; }

        /// <summary>The group for people no mapping matches; null for the default one.</summary>
        public int? DefaultGroupId { get; set; }

        public string? GroupClaim { get; set; }

        /// <summary>The provider's group (name or id) to HomePort group id. A change sends the whole list.</summary>
        public Dictionary<string, int>? GroupMappings { get; set; }

        /// <summary>For people in several of them: <c>first</c>, <c>highest_privilege</c> or <c>lowest_privilege</c>.</summary>
        public string? GroupMappingMode { get; set; }

        /// <summary>Update people's group every time they sign in.</summary>
        public bool UpdateGroupsOnLogin { get; set; }
    }

    /// <summary>A change that may let another provider, or another app at it, say who somebody is.</summary>
    internal interface IChangesWhoSignsIn
    {
        /// <summary>Confirms that the change may decide who signs in: a new provider, or one that's somewhere else now.</summary>
        bool ChangesWhoSignsIn { get; }
    }

    internal sealed class SingleSignOnChange : SingleSignOnArea, IConfirmed, IGivesAdminRights, IChangesWhoSignsIn
    {
        /// <summary>Confirms that the change may give people admin rights; without it, such a change is refused with who gets them.</summary>
        public bool GiveAdminRights { get; set; }

        /// <summary>Confirms that the change may decide who signs in; without it, turning on single sign-on with its providers is refused.</summary>
        public bool ChangesWhoSignsIn { get; set; }

        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    internal class SingleSignOnProviderArea : IWithSecrets, IWithChoices
    {
        public bool Enabled { get; set; }

        /// <summary>On the sign-in button; empty for the provider's own name.</summary>
        public string? Name { get; set; }

        /// <summary>Microsoft Entra only.</summary>
        public string? TenantId { get; set; }

        public string? ClientId { get; set; }

        /// <summary>The provider's <c>/.well-known/openid-configuration</c> address.</summary>
        public string? DiscoveryUrl { get; set; }

        /// <summary><c>secret</c>, <c>none</c> (a public client) or, for Microsoft Entra, <c>certificate</c>. Empty until somebody chose.</summary>
        public string? ClientAuth { get; set; }

        /// <summary>Whether a client secret is stored.</summary>
        [ReadOnly(true)]
        public bool ClientSecretSet { get; set; }

        /// <summary>Instead of a stored one: the file it's read from, <c>file:/run/secrets/name</c>. A token can't set it.</summary>
        public string? ClientSecretFile { get; set; }

        /// <summary><c>YYYY-MM-DD</c>, or empty.</summary>
        public string? ClientSecretExpires { get; set; }

        /// <summary>Empty for the provider's usual ones.</summary>
        public List<string>? Scopes { get; set; }

        /// <summary>Empty for the one all providers use.</summary>
        public string? GroupClaim { get; set; }

        /// <summary>The provider's group (name or id) to HomePort group id; empty for the ones all providers use. A change sends the whole list.</summary>
        public Dictionary<string, int>? GroupMappings { get; set; }

        /// <summary><c>global</c> (as for all providers), <c>on</c> or <c>off</c>.</summary>
        public string? UpdateGroupsOnLogin { get; set; }

        /// <summary>Link accounts by the user name or an unverified email this provider says.</summary>
        public bool TrustUsernames { get; set; }

        /// <summary>Link Admins' and Co-Admins' accounts by themselves too.</summary>
        public bool LinkAdmins { get; set; }

        /// <summary>Thumbprints (RFC 7638) of the only signing keys HomePort accepts; empty for any the provider publishes.</summary>
        public List<string>? PinnedKeys { get; set; }

        /// <summary>Microsoft Entra only: never ask Microsoft Graph.</summary>
        public bool IdTokenOnly { get; set; }

        /// <summary>Who must have done a second step there: <c>none</c>, <c>admins</c> or <c>everyone</c>.</summary>
        public string? TwoFactor { get; set; }

        /// <summary>Whether the provider's second step counts here. A token can't change it.</summary>
        public bool TrustProviderTwoFactor { get; set; }

        /// <summary>The <c>acr</c> value that means a second step was done. A token can't change it.</summary>
        public string? TwoFactorAcr { get; set; }

        /// <summary>Signing out of HomePort signs out there too. On for SHIP until somebody sets it.</summary>
        public bool SignOutAtProvider { get; set; }

        /// <summary>Take the provider's back-channel logout requests. On for SHIP until somebody sets it.</summary>
        public bool BackChannelLogout { get; set; }

        public bool FrontChannelLogout { get; set; }

        /// <summary>Ask the provider again after this many hours; 0 is off.</summary>
        public int RecheckHours { get; set; }

        [JsonIgnore]
        public Dictionary<string, DateTime> SecretsSet { get; init; } = [];

        [JsonIgnore]
        public IReadOnlyList<string> Choices { get; init; } = [];
    }

    internal sealed class SingleSignOnProviderChange : SingleSignOnProviderArea, IConfirmed, IGivesAdminRights, IChangesWhoSignsIn
    {
        /// <summary>Write-only; empty removes it. Needs <c>secrets:write</c>. Send it again when the provider's address or tenant changes.</summary>
        public string? ClientSecret { get; set; }

        /// <summary>Confirms that the change may give people admin rights; without it, such a change is refused with who gets them.</summary>
        public bool GiveAdminRights { get; set; }

        /// <summary>Confirms that the change may decide who signs in; without it, turning the provider on or pointing it somewhere else is refused.</summary>
        public bool ChangesWhoSignsIn { get; set; }

        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    private static void MapSingleSignOn(RouteGroupBuilder settings)
    {
        const string Area = "single-sign-on";
        MapSignIn<SingleSignOnArea, SingleSignOnChange>(settings, Area, "single sign-on: who may use it and which group they get (High risk to change, except the automatic redirect)",
            ReadSingleSignOnAsync, SaveSingleSignOnAsync, "changing who may use single sign-on and which group they get");

        const string What = "one single sign-on provider (High risk to change)";
        var rules = new Rules(AgentScopes.SigninWrite, "changing a single sign-on provider", ["clientSecret"]);
        DescribeGet<SingleSignOnProviderArea>(settings.MapGet($"/{Area}/{{provider}}", (string provider, AdminCall call, CancellationToken cancellationToken) =>
            OidcPresets.Find(provider) is { } preset
                ? GetAsync(call, (caller, cancel) => ReadProviderAsync(caller, preset, cancel), cancellationToken)
                : Task.FromResult(NoProvider.ToProblem())), Area + "-provider", What, GroupLevels.Admin);
        DescribePatch<SingleSignOnProviderArea, SingleSignOnProviderChange>(settings.MapPatch($"/{Area}/{{provider}}",
            (string provider, AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken) =>
            {
                if (OidcPresets.Find(provider) is not { } preset)
                {
                    return Task.FromResult(NoProvider.ToProblem());
                }

                var files = SecretFiles.UnknownCount;
                HashSet<string> named = [];
                return PatchAsync<SingleSignOnProviderArea, SingleSignOnProviderChange>(call, request, ifMatch, $"{Area}/{preset.Id}",
                    (caller, cancel) => ReadProviderAsync(caller, preset, cancel),
                    (caller, before, next, body, cancel) => SaveProviderAsync(caller, preset, before, next, body, named, files, cancel), rules, cancellationToken,
                    async (body, sent, cancel) => (named, files) = (sent, await SecretFileAsync(call, preset, body, sent, cancel)));
            }), Area + "-provider", What, rules.Write, GroupLevels.Admin);
    }

    private static readonly AdminError NoProvider = new(StatusCodes.Status404NotFound, $"The providers are {string.Join(", ", OidcPresets.All.Select(preset => preset.Id))}.");

    private static async Task<SingleSignOnArea> ReadSingleSignOnAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<OidcSettings>(OidcSettings.Section, cancellationToken);
        return new SingleSignOnArea
        {
            Enabled = saved.Enabled,
            AutoRedirect = saved.AutoRedirect,
            AutoRedirectProvider = saved.AutoRedirectProvider,
            AutoCreateUsers = saved.AutoCreateUsers,
            LinkExistingUsers = saved.LinkExistingUsers,
            DefaultGroupId = saved.DefaultGroupId,
            GroupClaim = saved.GroupClaim,
            GroupMappings = new(saved.GroupMappings ?? []),
            GroupMappingMode = saved.GroupMappingMode,
            UpdateGroupsOnLogin = saved.UpdateGroupsOnLogin,
        };
    }

    private static async Task<AdminError?> SaveSingleSignOnAsync(AdminCall call, SingleSignOnArea before, SingleSignOnArea next, SingleSignOnChange body, CancellationToken cancellationToken)
    {
        var redirectTo = next.AutoRedirectProvider?.Trim() ?? string.Empty;
        if ((next.GroupMappingMode == before.GroupMappingMode ? null
                : OneOf("groupMappingMode", next.GroupMappingMode, OidcSettings.ModeFirst, OidcSettings.ModeHighest, OidcSettings.ModeLowest)) is { } invalid)
        {
            return invalid;
        }

        if (redirectTo != before.AutoRedirectProvider && redirectTo.Length > 0 && OidcPresets.Find(redirectTo) is null)
        {
            return ApiBody.FieldError("autoRedirectProvider", NoProvider.Message);
        }

        if (next.DefaultGroupId != before.DefaultGroupId && next.DefaultGroupId is { } group && !await call.Db.Groups.AnyAsync(g => g.Id == group, cancellationToken))
        {
            return ApiBody.FieldError("defaultGroupId", "Pick a HomePort group that exists.");
        }

        var (mappings, wrong) = await MappingsAsync(call, before.GroupMappings!, next.GroupMappings, cancellationToken);
        if (mappings is null)
        {
            return wrong;
        }

        var store = Store(call);
        var stored = await store.GetCheckedAsync<OidcSettings>(OidcSettings.Section, cancellationToken);
        var saved = await store.GetCheckedAsync<OidcSettings>(OidcSettings.Section, cancellationToken);
        saved.Enabled = next.Enabled;
        saved.AutoRedirect = next.AutoRedirect;
        saved.AutoRedirectProvider = redirectTo;
        saved.AutoCreateUsers = next.AutoCreateUsers;
        saved.LinkExistingUsers = next.LinkExistingUsers;
        saved.DefaultGroupId = next.DefaultGroupId;
        saved.GroupClaim = next.GroupClaim == before.GroupClaim ? saved.GroupClaim : string.IsNullOrWhiteSpace(next.GroupClaim) ? "groups" : next.GroupClaim.Trim();
        saved.GroupMappings = mappings;
        saved.GroupMappingMode = next.GroupMappingMode!;
        saved.UpdateGroupsOnLogin = next.UpdateGroupsOnLogin;
        // A token doesn't bring a provider's second step back with the switch for all of them, as it can't for one (SaveProviderAsync).
        var untrusted = new Dictionary<OidcPreset, OidcProviderSettings>();
        if (call.IsToken && saved.Enabled && !stored.Enabled)
        {
            foreach (var preset in OidcPresets.All)
            {
                var provider = await store.GetCheckedAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(preset.Id), cancellationToken);
                if (provider is { Enabled: true, TrustProviderTwoFactor: true })
                {
                    provider.TrustProviderTwoFactor = false;
                    untrusted[preset] = provider;
                }
            }
        }

        return await SaveSsoAsync(call, now => untrusted.Aggregate(now with { Global = saved }, (config, p) => config.With(p.Key.Id, p.Value)), body, SecretFiles.UnknownCount,
            async () =>
            {
                if (await OidcAdminActions.SaveGlobalAsync(call, stored, saved, null, cancellationToken) is { } refused)
                {
                    return refused;
                }

                foreach (var (preset, provider) in untrusted)
                {
                    await store.SaveAsync(OidcProviderSettings.SectionFor(preset.Id), provider, cancellationToken);
                    AdminAudit.Add(call.Db, call.Caller, call.Time, OidcAdminActions.ProviderAction,
                        $"{preset.Id}: its second step doesn't count until a person says so, because an API token turned single sign-on on");
                }

                await call.Db.SaveChangesAsync(cancellationToken);
                return null;
            }, cancellationToken);
    }

    private static async Task<SingleSignOnProviderArea> ReadProviderAsync(AdminCall call, OidcPreset preset, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(preset.Id), cancellationToken);
        var secrets = await SecretsSetAsync(call, [OidcProviderSettings.SecretName(preset.Id)], cancellationToken);
        var isShip = await ShipSignIn.IsShipAsync(call.Services, preset, cancellationToken);
        return new SingleSignOnProviderArea
        {
            Enabled = saved.Enabled,
            Name = saved.Name,
            TenantId = saved.TenantId,
            ClientId = saved.ClientId,
            DiscoveryUrl = ShownUrl(saved.DiscoveryUrl),
            ClientAuth = saved.ClientAuth,
            ClientSecretSet = secrets.Count > 0,
            ClientSecretFile = saved.ClientSecretFile,
            ClientSecretExpires = saved.ClientSecretExpires,
            Scopes = [.. saved.Scopes],
            GroupClaim = saved.GroupClaim,
            GroupMappings = new(saved.GroupMappings ?? []),
            UpdateGroupsOnLogin = saved.UpdateGroupsOnLogin,
            TrustUsernames = saved.TrustUsernames,
            LinkAdmins = saved.LinkAdmins,
            PinnedKeys = [.. saved.PinnedKeys],
            IdTokenOnly = saved.IdTokenOnly,
            TwoFactor = saved.TwoFactor,
            TrustProviderTwoFactor = saved.TrustProviderTwoFactor,
            TwoFactorAcr = saved.TwoFactorAcr,
            SignOutAtProvider = saved.SignsOutAtProvider(isShip),
            BackChannelLogout = saved.AcceptsBackChannelLogout(isShip),
            FrontChannelLogout = saved.FrontChannelLogout,
            RecheckHours = saved.RecheckHours,
            SecretsSet = secrets,
            Choices = [.. saved.SignOutChosen ? ["signOutAtProvider"] : Array.Empty<string>(), .. saved.BackChannelChosen ? ["backChannelLogout"] : Array.Empty<string>()],
        };
    }

    /// <summary>
    /// Whether the provider's secret file can be read, before the write lock: a slow folder would hold up every other
    /// write. It only counts for the same reference, so a change in between is safe. A token never picks the file.
    /// </summary>
    private static async Task<SecretFiles> SecretFileAsync(
        AdminCall call, OidcPreset preset, SingleSignOnProviderChange body, HashSet<string> sent, CancellationToken cancellationToken)
    {
        var provider = await Store(call).GetCheckedAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(preset.Id), cancellationToken);
        if (!call.IsToken && sent.Contains(nameof(body.ClientSecretFile)))
        {
            provider.ClientSecretFile = body.ClientSecretFile?.Trim() ?? string.Empty;
        }

        return await SignInMethods.PrepareSaveAsync(call.Services.GetRequiredService<SecretStore>(), preset.Id, provider, cancellationToken);
    }

    private static async Task<AdminError?> SaveProviderAsync(AdminCall call, OidcPreset preset, SingleSignOnProviderArea before, SingleSignOnProviderArea next,
        SingleSignOnProviderChange body, HashSet<string> sent, SecretFiles files, CancellationToken cancellationToken)
    {
        if (call.IsToken && (next.ClientSecretFile != before.ClientSecretFile || next.TrustProviderTwoFactor != before.TrustProviderTwoFactor || next.TwoFactorAcr != before.TwoFactorAcr))
        {
            return SignInChanges.PersonOnly("Which file a client secret is read from, and whether a provider's second step counts, are set by a person, on the provider's page.");
        }

        if (((next.UpdateGroupsOnLogin == before.UpdateGroupsOnLogin ? null
                : OneOf("updateGroupsOnLogin", next.UpdateGroupsOnLogin, OidcProviderSettings.UpdateGlobal, OidcProviderSettings.UpdateOn, OidcProviderSettings.UpdateOff))
            ?? (next.TwoFactor == before.TwoFactor ? null
                : OneOf("twoFactor", next.TwoFactor, OidcProviderSettings.TwoFactorNone, OidcProviderSettings.TwoFactorAdmins, OidcProviderSettings.TwoFactorEveryone))
            ?? (next.RecheckHours is < 0 or > OidcProviderSettings.MaxRecheckHours
                ? ApiBody.FieldError("recheckHours", $"recheckHours is between 0 (off) and {OidcProviderSettings.MaxRecheckHours}.") : null)) is { } invalid)
        {
            return invalid;
        }

        var (discovery, expires) = (next.DiscoveryUrl?.Trim() ?? string.Empty, next.ClientSecretExpires?.Trim() ?? string.Empty);
        if (discovery != before.DiscoveryUrl && discovery.Length > 0 && !(WebAddress(discovery) is { } url && (url.Scheme == Uri.UriSchemeHttps || url.IsLoopback)))
        {
            return ApiBody.FieldError("discoveryUrl", "discoveryUrl is an https:// address without a user name or password, or empty.");
        }

        if (expires != before.ClientSecretExpires && expires.Length > 0 && new OidcProviderSettings { ClientSecretExpires = expires }.ClientSecretExpiryDate is null)
        {
            return ApiBody.FieldError("clientSecretExpires", "clientSecretExpires is a date like 2030-01-31, or empty.");
        }

        var (mappings, wrong) = await MappingsAsync(call, before.GroupMappings!, next.GroupMappings, cancellationToken);
        if (mappings is null)
        {
            return wrong;
        }

        var section = OidcProviderSettings.SectionFor(preset.Id);
        var stored = await Store(call).GetCheckedAsync<OidcProviderSettings>(section, cancellationToken);
        var saved = await Store(call).GetCheckedAsync<OidcProviderSettings>(section, cancellationToken);
        saved.Enabled = next.Enabled;
        saved.Name = next.Name ?? string.Empty;
        saved.TenantId = next.TenantId?.Trim() ?? string.Empty;
        saved.ClientId = next.ClientId?.Trim() ?? string.Empty;
        saved.DiscoveryUrl = discovery == before.DiscoveryUrl ? saved.DiscoveryUrl : discovery;
        saved.ClientAuth = next.ClientAuth ?? OidcProviderSettings.AuthNotChosen;
        saved.ClientSecretFile = next.ClientSecretFile?.Trim() ?? string.Empty;
        saved.ClientSecretExpires = expires;
        saved.Scopes = [.. (next.Scopes ?? []).SelectMany(scope => (scope ?? string.Empty).Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];
        saved.GroupClaim = next.GroupClaim ?? string.Empty;
        saved.GroupMappings = mappings;
        saved.UpdateGroupsOnLogin = next.UpdateGroupsOnLogin!;
        saved.TrustUsernames = next.TrustUsernames;
        saved.LinkAdmins = next.LinkAdmins;
        // As they're saved: an empty one pins nothing, and that's compared below.
        saved.PinnedKeys = OidcKeyPins.Normalize([.. (next.PinnedKeys ?? []).Select(key => key ?? string.Empty)]);
        saved.IdTokenOnly = next.IdTokenOnly;
        saved.TwoFactor = next.TwoFactor!;
        saved.TrustProviderTwoFactor = next.TrustProviderTwoFactor;
        saved.TwoFactorAcr = next.TwoFactorAcr ?? string.Empty;
        // As on the page: SHIP's are on until somebody chooses, and sending the value it has is choosing too.
        if (sent.Contains(nameof(body.SignOutAtProvider)))
        {
            (saved.SignOutAtProvider, saved.SignOutChosen) = (next.SignOutAtProvider, true);
        }

        if (sent.Contains(nameof(body.BackChannelLogout)))
        {
            (saved.BackChannelLogout, saved.BackChannelChosen) = (next.BackChannelLogout, true);
        }

        saved.FrontChannelLogout = next.FrontChannelLogout;
        saved.RecheckHours = next.RecheckHours;
        if (call.IsToken && saved.ClientSecretFile.Length > 0 && CredentialBindings.NeedsSecretsAgain(section, stored, saved))
        {
            return SignInChanges.PersonOnly("This provider's client secret is read from a file, so a person points it somewhere else, on its page.");
        }

        // It's on for a provider nobody set up yet. A token doesn't bring that along, nor by turning a provider on.
        if (call.IsToken && ((saved.Enabled && !stored.Enabled) || !OidcAdminRights.SameTarget(preset, stored, saved)))
        {
            saved.TrustProviderTwoFactor = false;
        }

        // The save itself switches off what was trusted at another address, and records it.
        var kept = OidcAdminRights.AsSaved(preset, stored, saved);
        return await SaveSsoAsync(call, now => now.With(preset.Id, kept), body, files,
            () => OidcAdminActions.SaveProviderAsync(call, preset.Id, saved, body.ClientSecret ?? SecretStore.Masked, null, cancellationToken), cancellationToken);
    }

    /// <summary>What both single sign-on areas check around their save: what it does to who gets in, and what else needs it.</summary>
    private static async Task<AdminError?> SaveSsoAsync<TBody>(
        AdminCall call, Func<OidcConfig, OidcConfig> change, TBody body, SecretFiles files, Func<Task<AdminError?>> save, CancellationToken cancellationToken)
        where TBody : IGivesAdminRights, IChangesWhoSignsIn
    {
        var before = await OidcConfig.LoadAsync(Store(call), cancellationToken);
        var after = change(before);
        if (WhoSignsIn(call, OidcAdminRights.NewlyTrusted(before, after), body) is { } unasked)
        {
            return unasked;
        }

        if (AdminRights(call, await OidcAdminRights.QuestionAsync(call.Db, Store(call), change, cancellationToken), body) is { } rights)
        {
            return rights;
        }

        if (DeadRedirect(after) is { } provider && DeadRedirect(before) != provider)
        {
            return RedirectDepends(provider);
        }

        var redirectProved = await ProvedAsync(call, before, Redirect(before), files, cancellationToken);
        var shipWorked = await ShipMode.IsOnAsync(call.Db, cancellationToken) && await ShipMode.AddressProblemAsync(call.Db, cancellationToken) is null;
        var shipProved = shipWorked ? await ShipProvedAsync(before) : null;
        if (await SignInMethods.KeepAnAdminWayInAsync(call.Services, files, SigninSettingsAdmin.NoAdminLeft, save, cancellationToken) is { } refused)
        {
            return refused;
        }

        // Once it's saved, secret included; a refusal takes the save back.
        if (Redirect(after) is { } redirect &&
            Stopped(Redirect(before)?.Id == redirect.Id ? redirectProved : null, await ProvedAsync(call, after, redirect, files, cancellationToken)))
        {
            return RedirectDepends(redirect.Id);
        }

        return shipWorked && (await ShipMode.AddressProblemAsync(call.Db, cancellationToken) is not null || Stopped(shipProved, await ShipProvedAsync(after)))
            ? new AdminError(StatusCodes.Status409Conflict,
                "HomePort takes its people from SHIP, and they couldn't sign in with it after this. A person stops following SHIP first, on the page Users and groups from SHIP.",
                Code: "signin.ship-depends")
            : null;

        // It can't be used now, and it wasn't like that already. Without a secret nobody knows about one whose clientAuth nobody chose, unless there was a secret before.
        static bool Stopped(bool? proved, bool? proves) => proves is false ? proved is not false : proves is null && proved is true;

        static AdminError RedirectDepends(string provider) => new(StatusCodes.Status409Conflict,
            $"The sign-in page goes straight to {provider} (autoRedirectProvider), and nobody could sign in with it after this. Change autoRedirect in single-sign-on first.",
            Code: "signin.redirect-depends");

        // The one people sign in to SHIP with.
        async Task<bool?> ShipProvedAsync(OidcConfig config) =>
            await ProvedAsync(call, config, OidcPresets.Find((await ShipMode.ProviderIdsAsync(call.Db, cancellationToken)).FirstOrDefault(config.IsUsable)), files, cancellationToken);
    }

    /// <summary>The provider the sign-in page goes straight to, or null.</summary>
    private static OidcPreset? Redirect(OidcConfig config) =>
        config.Global is { Enabled: true, AutoRedirect: true } ? OidcPresets.Find(config.Global.AutoRedirectProvider.Trim()) : null;

    /// <summary>
    /// Whether HomePort has what it proves itself with to a provider, secret or file, as saved now. Null when that isn't
    /// known: there's no secret, and nobody said whether it needs one (or there's no provider).
    /// </summary>
    private static async Task<bool?> ProvedAsync(AdminCall call, OidcConfig config, OidcPreset? preset, SecretFiles files, CancellationToken cancellationToken)
    {
        if (preset is null)
        {
            return null;
        }

        var provider = config.GetProvider(preset.Id);
        return await SignInMethods.ProvesItselfAsync(preset, provider, call.Services.GetService<EntraCertificate>(), call.Services.GetRequiredService<SecretStore>(), files, cancellationToken) ? true
            : provider.ClientAuthChosen ? false
            : null;
    }

    /// <summary>
    /// The provider the sign-in page goes straight to although nobody can sign in with it, or null. With single sign-on
    /// switched off altogether the sign-in page shows as usual, so that's only a pause.
    /// </summary>
    private static string? DeadRedirect(OidcConfig config) =>
        config.Global is { Enabled: true, AutoRedirect: true } && config.Global.AutoRedirectProvider.Trim() is { Length: > 0 } id &&
        !(OidcPresets.Find(id) is { } preset && config.IsUsable(id) && OidcAdmin.Missing(preset, config.GetProvider(preset.Id)).Count == 0)
            ? id
            : null;

    /// <summary>The mappings to store, checked as the page checks them: only what's new or different.</summary>
    private static async Task<(Dictionary<string, int>? Mappings, AdminError? Problem)> MappingsAsync(
        AdminCall call, Dictionary<string, int> before, Dictionary<string, int>? next, CancellationToken cancellationToken)
    {
        List<GroupMappingRow> rows = [];
        foreach (var (source, group) in next ?? [])
        {
            rows.Add(before.TryGetValue(source, out var had) && had == group
                ? new GroupMappingRow { Source = source, GroupId = group, LoadedSource = source, LoadedGroupId = group }
                : new GroupMappingRow { Source = source, GroupId = group });
        }

        if (!GroupMappingRows.TryBuild(rows, out var mappings, out var error))
        {
            return (null, ApiBody.FieldError("groupMappings", error));
        }

        // New ones were refused above. Two from before stay as they are, in their order: the first one counts.
        foreach (var same in mappings.Keys.GroupBy(key => key.Trim(), StringComparer.OrdinalIgnoreCase).Where(same => same.Count() > 1))
        {
            if (!same.SequenceEqual(before.Keys.Where(same.Contains)))
            {
                return (null, ApiBody.FieldError("groupMappings", $"\"{same.Key}\" is mapped more than once, and the first one counts. Keep one of them, or leave their order as it was."));
            }
        }

        var groups = await call.Db.Groups.AsNoTracking().Select(g => g.Id).ToListAsync(cancellationToken);
        return rows.Exists(row => !row.IsUntouched && !groups.Contains(row.GroupId!.Value))
            ? (null, ApiBody.FieldError("groupMappings", "Map to HomePort groups that exist."))
            : (mappings, null);
    }
}
