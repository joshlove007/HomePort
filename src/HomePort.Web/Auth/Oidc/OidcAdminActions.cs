using System.Data;
using System.Text.Json;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using HomePort.Web.Settings;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The single sign-on admin pages' changes, checked on the server. Which providers HomePort trusts, who may sign in and
/// which group they get decide who becomes what in HomePort, so only Admins may change them. Co-Admins can view the
/// settings and choose the sign-in page's auto-redirect. An admin page stays open as long as its connection, so every
/// change first re-reads the caller from the database: their session must still be active (not revoked or expired,
/// the account not locked or disabled) and their current group high enough.
/// </summary>
internal static class OidcAdminActions
{
    public const string NotAllowed = "Your session has ended or you may no longer change these settings. Reload the page.";
    public const string AdminOnly = "Only Admins can change this.";

    /// <summary>Audit action: a provider was allowed to link admin accounts by itself (it raises a security alert).</summary>
    public const string LinkAdminsAction = "oidc.link-admins";

    /// <summary>Audit action: a provider's settings or client secret changed (it raises a security alert).</summary>
    public const string ProviderAction = "oidc.provider";

    /// <summary>Audit action: who may sign in with single sign-on, or which group they get, changed.</summary>
    public const string GlobalAction = "oidc.global";

    /// <summary>Audit action: single sign-on may now make people Admins or Co-Admins in a new way (it raises a security alert).</summary>
    public const string AdminGroupsAction = "oidc.admin-groups";

    /// <summary>The wrong-code limit for confirming these changes.</summary>
    public static readonly string ConfirmPurpose = IdentityProtectionNames.HomePort.SsoSettingsCodePurpose;
    public const string NotSsoLink = "That isn't a single sign-on link, so it can't be removed here.";
    public const string ConfirmFirst = "Unlink your own sign-ins under Account > Security. It asks you to confirm it's you first.";
    public const string LastSignInMethod = "That's your last way to sign in. " + AnotherWayFirst;
    public const string AnotherWayFirst = "Set a password or link another sign-in first. If your password's two-factor step can't be completed any more, ask an Admin to reset it, or check that your other sign-in method still works.";
    public const string GlobalAdminOnly = "Only Admins can change who can sign in, which group people get and how groups are mapped.";
    public const string AdminGroupsAdminOnly = "Only Admins can map people to the Admin or Co-Admin group.";
    public const string UnknownClientAuth = "Choose how HomePort proves itself to the provider: a client secret, nothing (a public client) or, for Entra ID, a certificate.";
    public const string InvalidPin = "A pinned signing key must be a SHA-256 thumbprint: 43 characters of base64url.";
    public const string TooManyPins = "At most 20 pinned signing keys may be saved.";
    public const string ReenterClientSecret =
        "Enter the client secret again, or clear it. You changed where HomePort finds this provider (the discovery URL or tenant), " +
        "or that can't be read any more, and HomePort only sends a stored secret to the provider it was saved for.";

    /// <summary>The caller's group as it is now, or null when their session is no longer active.</summary>
    internal static async Task<int?> CurrentGroupAsync(HomePortDb db, CurrentUser caller, DateTime now, CancellationToken cancellationToken) =>
        caller.SessionId is { } sessionId && await Sessions.FindActiveAsync(db, sessionId, now, cancellationToken) is { } session && session.UserId == caller.Id
            ? session.GroupId
            : null;

    public static Task<bool> IsAdminAsync(IServiceScopeFactory scopes, CurrentUser caller, CancellationToken cancellationToken) =>
        InScopeAsync(scopes, (db, services) => IsAdminAsync(db, caller, Now(services), cancellationToken));

    /// <summary>
    /// Saves the global settings, or returns why not. Co-Admins may only change the auto-redirect choice, which is copied
    /// onto the settings as stored right now; the caller check, that read and the save are one write transaction. An
    /// Admin changing who may sign in or which group they get confirms it's them (<paramref name="confirmation"/>).
    /// </summary>
    public static Task<string?> SaveGlobalAsync(
        IServiceScopeFactory scopes, CurrentUser caller, OidcSettings submitted, Confirmation confirmation, CancellationToken cancellationToken) =>
        SaveGlobalAsync(scopes, caller, submitted, loaded: null, confirmation, cancellationToken);

    /// <summary>
    /// <see cref="SaveGlobalAsync(IServiceScopeFactory, CurrentUser, OidcSettings, Confirmation, CancellationToken)"/> from
    /// a form that started from <paramref name="loaded"/>. When the form changes nothing about who may sign in or which
    /// group they get, those settings stay as they're stored now, so a page opened earlier can't undo another tab's change
    /// without asking.
    /// </summary>
    public static Task<string?> SaveGlobalAsync(
        IServiceScopeFactory scopes, CurrentUser caller, OidcSettings submitted, OidcSettings? loaded, Confirmation confirmation,
        CancellationToken cancellationToken, RightsQuestion? agreed = null) =>
        InScopeAsync(scopes, async (db, services) => await KeepingAWayInAsync(db, services, await SignInMethods.PrepareSaveAsync(services, cancellationToken), async () =>
        {
            var group = await CurrentGroupAsync(db, caller, Now(services), cancellationToken);
            if (group is not { } current || !GroupLevels.Allows(current, GroupLevels.CoAdmin))
            {
                return NotAllowed;
            }

            var store = services.GetRequiredService<SettingsStore>();
            var stored = await store.GetAsync<OidcSettings>(OidcSettings.Section, cancellationToken);
            if (current == GroupLevels.Admin)
            {
                return (await SaveGlobalAsync(AdminCall.ForPage(services, caller), stored, SharedAsSaved(stored, submitted, loaded), confirmation, cancellationToken, agreed))?.Message;
            }

            if (GrantsAdminGroups(submitted) && !SameTargets(stored, submitted))
            {
                return AdminGroupsAdminOnly;
            }

            if (PrivilegeChanged(stored, submitted))
            {
                return GlobalAdminOnly;
            }

            stored.AutoRedirect = submitted.AutoRedirect;
            stored.AutoRedirectProvider = submitted.AutoRedirectProvider;
            await store.SaveAsync(OidcSettings.Section, stored, cancellationToken);
            return null;
        }, cancellationToken));

    /// <summary>What saving <paramref name="form"/> over <paramref name="stored"/> leaves: one that changes nothing about access since <paramref name="loaded"/> keeps it as it is now.</summary>
    public static OidcSettings SharedAsSaved(OidcSettings stored, OidcSettings form, OidcSettings? loaded)
    {
        var saved = FormSnapshot.Copy(form);
        if (loaded is not null && !stored.Damaged && !PrivilegeChanged(loaded, form))
        {
            KeepAccess(stored, saved);
        }

        return saved;
    }

    /// <summary>
    /// The save itself, for an Admin: the pages and the admin API share it. In the caller's write transaction, where
    /// <paramref name="stored"/> was read, and under <see cref="SignInMethods.KeepAnAdminWayInAsync"/>.
    /// </summary>
    /// <param name="agreed">The question the Admin said yes to, if there was one (<see cref="OidcAdminRights.NeedsAnotherYesAsync"/>).</param>
    public static async Task<AdminError?> SaveGlobalAsync(
        AdminCall call, OidcSettings stored, OidcSettings submitted, Confirmation? confirmation, CancellationToken cancellationToken, RightsQuestion? agreed = null)
    {
        if (await OidcAdminRights.NeedsAnotherYesAsync(call.Db, call.Services.GetRequiredService<SettingsStore>(), now => OidcAdminRights.WithShared(now, submitted), agreed, cancellationToken))
        {
            return new(StatusCodes.Status409Conflict, HeldChanged);
        }

        // What can't be read may have let in fewer.
        var privileged = stored.Damaged || PrivilegeChanged(stored, submitted);
        if (privileged && await SignInChanges.ConfirmAsync(call, confirmation, ConfirmPurpose, cancellationToken) is { } refused)
        {
            return refused;
        }

        await StoreGlobalAsync(call, stored, submitted, cancellationToken);
        return null;
    }

    private static async Task StoreGlobalAsync(AdminCall call, OidcSettings stored, OidcSettings submitted, CancellationToken cancellationToken)
    {
        var store = call.Services.GetRequiredService<SettingsStore>();
        var before = await OidcConfig.LoadAsync(store, cancellationToken);
        foreach (var (id, provider) in OidcAdminRights.WithShared(before with { Global = stored }, submitted).Providers.Where(p => p.Value != before.Providers[p.Key]))
        {
            if (before.Providers[id].Damaged)
            {
                // A copy no longer says that it only stands in.
                throw new DamagedSettingsException($"The stored settings of '{id}' can't be read, so they can't be changed a bit at a time.");
            }

            await store.SaveAsync(OidcProviderSettings.SectionFor(id), provider, cancellationToken);
            AuditHeldToo(call, id, provider.HeldGroups.Except(before.Providers[id].HeldGroups));
        }

        SettingsRepair.Audit(call.Db, call.Caller, call.Time, OidcSettings.Section, stored);
        await store.SaveWholeAsync(OidcSettings.Section, submitted, cancellationToken);
        if (stored.Damaged || PrivilegeChanged(stored, submitted))
        {
            AdminAudit.Add(call.Db, call.Caller, call.Time, GlobalAction, DescribeGlobal(submitted));
            if (GrantsAdminGroups(submitted) && !SameTargets(stored, submitted))
            {
                AdminAudit.Add(call.Db, call.Caller, call.Time, AdminGroupsAction, "Single sign-on may make people Admins or Co-Admins");
            }

            await call.Db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Saves a provider's settings and client secret (as <see cref="SecretStore.ApplyAsync"/> takes it), Admins only. Both
    /// in one transaction, so the client id and its secret never get out of step. Whoever controls a provider can sign in
    /// as anyone linked to it, and its second step can stand in for a HomePort code, so any change is confirmed
    /// (<paramref name="confirmation"/>), recorded and raises a security alert.
    /// </summary>
    /// <param name="loaded">What the caller's form started from, when that may be older than what's saved now.</param>
    /// <param name="forgotten">Hears what was switched off with a new address, tenant or client (<see cref="OidcAdminRights.ForgetTrust"/>), if anything.</param>
    /// <param name="agreed">As the other overload takes it.</param>
    /// <param name="turnOn">As the other overload takes it.</param>
    public static async Task<string?> SaveProviderAsync(
        IServiceScopeFactory scopes, CurrentUser caller, string providerId, OidcProviderSettings submitted, string? secret, Confirmation confirmation,
        CancellationToken cancellationToken, Action<IReadOnlyList<string>>? forgotten = null, OidcProviderSettings? loaded = null, RightsQuestion? agreed = null, bool turnOn = false)
    {
        IReadOnlyList<string> off = [];
        var error = await InScopeAsync(scopes, async (db, services) => await KeepingAWayInAsync(db, services, await FileOfAsync(db, services, caller, providerId, submitted, cancellationToken), async () =>
        {
            if (!await IsAdminAsync(db, caller, Now(services), cancellationToken))
            {
                return AdminOnly;
            }

            return (await SaveProviderAsync(AdminCall.ForPage(services, caller), providerId, submitted, secret, confirmation, cancellationToken, loaded, names => off = names, agreed: agreed, turnOn: turnOn))?.Message;
        }, cancellationToken));
        // Only now it's sure: the last-way-in check may still have taken the save back.
        if (error is null)
        {
            forgotten?.Invoke(off);
        }

        return error;
    }

    /// <summary>
    /// The save itself, for an Admin: the provider pages and the admin API share it. In the caller's write transaction, and
    /// under <see cref="SignInMethods.KeepAnAdminWayInAsync"/>.
    /// </summary>
    /// <param name="loaded">As the other overload takes it.</param>
    /// <param name="forgotten">Hears what this save switches off. It's only sure once the caller's transaction is committed.</param>
    /// <param name="hold">Mapped groups to hold back from now on, besides those held already (<see cref="OidcProviderSettings.HeldGroups"/>).</param>
    /// <param name="connected"><paramref name="secret"/> is one Connect SHIP got (<see cref="OidcProviderSettings.SecretConnected"/>).</param>
    /// <param name="agreed">
    /// The question the Admin said yes to, if there was one. Nothing is saved when this save would do anything else by now
    /// (<see cref="OidcAdminRights.NeedsAnotherYesAsync"/>), and no mapping stops waiting that it didn't name.
    /// </param>
    /// <param name="turnOn">Turns single sign-on itself on in the same save, when it's off.</param>
    public static async Task<AdminError?> SaveProviderAsync(
        AdminCall call, string providerId, OidcProviderSettings submitted, string? secret, Confirmation? confirmation, CancellationToken cancellationToken,
        OidcProviderSettings? loaded = null, Action<IReadOnlyList<string>>? forgotten = null, IReadOnlyList<string>? hold = null, RightsQuestion? agreed = null,
        bool turnOn = false, bool connected = false)
    {
        if (!KnownClientAuth(providerId, submitted.ClientAuth))
        {
            return Invalid(UnknownClientAuth);
        }

        var pins = OidcKeyPins.Normalize(submitted.PinnedKeys);
        if (pins.Count > OidcKeyPins.MaxPins)
        {
            return Invalid(TooManyPins);
        }

        if (!pins.All(OidcKeyPins.IsWellFormed))
        {
            return Invalid(InvalidPin);
        }

        // The assurance settings only keep values sign-in understands.
        submitted.PinnedKeys = pins;
        submitted.TwoFactor = submitted.TwoFactor is OidcProviderSettings.TwoFactorAdmins or OidcProviderSettings.TwoFactorEveryone
            ? submitted.TwoFactor
            : OidcProviderSettings.TwoFactorNone;
        submitted.TwoFactorAcr = OidcSessionInfo.Cut((submitted.TwoFactorAcr ?? string.Empty).Trim())!;
        submitted.RecheckHours = Math.Clamp(submitted.RecheckHours, 0, OidcProviderSettings.MaxRecheckHours);

        if (submitted.IsPublicClient)
        {
            // A public client has no secret, so no secret expiry to warn about.
            submitted.ClientSecretExpires = string.Empty;
        }

        var store = call.Services.GetRequiredService<SettingsStore>();
        var secrets = call.Services.GetRequiredService<SecretStore>();
        var section = OidcProviderSettings.SectionFor(providerId);
        var stored = await store.GetToRepairAsync<OidcProviderSettings>(section, cancellationToken);
        submitted.ClientSecretFile = submitted.ClientSecretFile.Trim();
        if (secrets.Files.ProblemWithChange(stored.ClientSecretFile, submitted.ClientSecretFile) is { } fileProblem)
        {
            return Invalid(fileProblem);
        }

        var hadSecret = await secrets.ExistsAsync(OidcProviderSettings.SecretName(providerId), cancellationToken);
        if (SecretStore.IsMasked(secret) && hadSecret && CredentialBindings.NeedsSecretsAgain(section, stored, submitted))
        {
            return Invalid(ReenterClientSecret);
        }

        if (CredentialBindings.FileProblem(section, stored, submitted) is { } movedFile)
        {
            return Invalid(movedFile);
        }

        // The attribute mapping has its own page (User attributes); keep what that saved.
        submitted.Attributes = stored.Attributes;
        // A copy: a refused save is tried again with the same form, which must still say what it's about to switch off.
        submitted = FormSnapshot.Copy(submitted);
        // The form doesn't say what's held: one from before a connect would let it all go. A name stays held without its
        // mapping too, so taking the mapping away and adding it again isn't a way around HeldMappings.
        // Pointed at something else than the SHIP they were held for, a yes lets go of those its question named. Connecting lets none go.
        var preset = OidcPresets.Find(providerId)!;
        var shared = await store.GetAsync<OidcSettings>(OidcSettings.Section, cancellationToken);
        var after = OidcAdminRights.HoldAfter(preset, stored, submitted, shared, g => agreed?.LetGo.Any(a => a.Is(providerId, g)) == true);
        var letGo = hold is null ? after.LetGo : [];
        submitted.HeldGroups = [.. (hold is null ? after.Groups : [.. stored.HeldGroups, .. hold, .. after.Too]).Distinct(StringComparer.OrdinalIgnoreCase)];
        submitted.HeldFor = submitted.HeldGroups.Count == 0 ? null : hold is null ? after.For : OidcAdminRights.AddressText(preset, submitted);
        // Only Connect gives what to hold, and there it's SHIP. A form can't say so.
        submitted.ConnectedShip = hold is null ? stored.ConnectedShip : ShipSignIn.Origin(submitted.DiscoveryUrl);
        // Nor does it say where the secret came from. Another client or address forgets it in ForgetTrust.
        submitted.SecretConnected = submitted.ClientSecretFile == stored.ClientSecretFile && submitted.IsPublicClient == stored.IsPublicClient ? stored.SecretConnected : null;
        var off = OidcAdminRights.ForgetTrust(OidcPresets.Find(providerId)!, stored, submitted,
            await ProviderConnection.ChangedAtAsync(call.Db, section, call.Time.GetUtcNow().UtcDateTime, cancellationToken), loaded);
        var on = shared;
        if (turnOn && !shared.Enabled)
        {
            if (shared.Damaged)
            {
                return AdminWrite.Damaged;
            }

            on = FormSnapshot.Copy(shared);
            on.Enabled = true;
        }

        if (await OidcAdminRights.NeedsAnotherYesAsync(call.Db, store, now => (now with { Global = on }).With(providerId, submitted), agreed, cancellationToken))
        {
            return new(StatusCodes.Status409Conflict, HeldChanged);
        }

        secret = SecretStore.Cleaned(OidcProviderSettings.SecretName(providerId), secret);
        var secretChanged = !SecretStore.IsMasked(secret) && ((secret ?? string.Empty).Length > 0 || hadSecret);
        if (secretChanged)
        {
            submitted.SecretConnected = null;
        }

        if (!stored.Damaged && !secretChanged && on == shared && JsonSerializer.Serialize(stored) == JsonSerializer.Serialize(submitted))
        {
            return null;
        }

        if (await SignInChanges.ConfirmAsync(call, confirmation, ConfirmPurpose, cancellationToken) is { } refused)
        {
            return refused;
        }

        SettingsRepair.Audit(call.Db, call.Caller, call.Time, section, stored);
        await secrets.ApplyAsync(OidcProviderSettings.SecretName(providerId), secret ?? string.Empty, cancellationToken);
        if (connected)
        {
            submitted.SecretConnected = await Connect.ConnectedSecrets.WrittenAsync(call.Db, providerId, cancellationToken);
        }

        await store.SaveWholeAsync(section, submitted, cancellationToken);
        AdminAudit.Add(call.Db, call.Caller, call.Time, ProviderAction, $"{providerId} settings saved" + (secretChanged ? ", with a new client secret" : string.Empty) +
            CredentialBindings.AuditWords(section, stored, submitted) +
            (off.Count > 0 ? "; switched off with it: " + OidcAdminRights.Listed(off) : string.Empty));
        AuditHeldToo(call, providerId, after.Too);
        if (letGo.Count > 0)
        {
            AdminAudit.Add(call.Db, call.Caller, call.Time, AdminGroupsAction, $"{providerId}: group mappings that waited count at the new address: {string.Join(", ", letGo.Select(g => $"{g} (level {agreed!.LetGo.First(a => a.Is(providerId, g)).Level})"))}");
        }

        if (submitted.LinkAdmins && !stored.LinkAdmins)
        {
            AdminAudit.Add(call.Db, call.Caller, call.Time, LinkAdminsAction, $"{providerId} may link admin accounts automatically");
        }

        await call.Db.SaveChangesAsync(cancellationToken);
        if (on != shared)
        {
            await StoreGlobalAsync(call, shared, on, cancellationToken);
        }

        forgotten?.Invoke(off);
        return null;
    }

    private static void AuditHeldToo(AdminCall call, string providerId, IEnumerable<string> names)
    {
        if (names.ToList() is { Count: > 0 } held)
        {
            AdminAudit.Add(call.Db, call.Caller, call.Time, AdminGroupsAction, HeldTooText(providerId, held));
        }
    }

    /// <summary>
    /// The import's side of it (<see cref="HoldBackMappings"/>): what it changes lets no mapping count that has to wait, whether single
    /// sign-on is on or off now, and the report says where an Admin allows it.
    /// </summary>
    public static async Task<Func<CancellationToken, Task<IReadOnlyList<string>>>> HoldForImportAsync(IServiceProvider services, ImportOptions options, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var before = await OidcConfig.LoadAsync(store, cancellationToken);
        return async token =>
        {
            var saved = await OidcConfig.LoadAsync(store, token);
            var notes = new List<string>();
            foreach (var (id, provider) in OidcAdminRights.Holding(before, saved).Providers.Where(p => p.Value != saved.Providers[p.Key]))
            {
                var name = OidcPresets.Find(id)!.NameFor(provider);
                if (saved.Providers[id].Damaged)
                {
                    // A copy no longer says that it only stands in.
                    throw new ImportException($"HomePort can't read the sign-in settings of {name}, and a group mapping from Organizr may have to wait for an Admin there. Repair them under Admin > Single sign-on > {name}, then import again.");
                }

                await store.SaveAsync(OidcProviderSettings.SectionFor(id), provider, token);
                var held = provider.HeldGroups.Except(saved.Providers[id].HeldGroups).ToList();
                var detail = HeldTooText(id, held);
                var db = services.GetRequiredService<HomePortDb>();
                db.AuditLog.Add(new AuditEntry
                {
                    Time = Now(services),
                    UserId = options.ActorUserId,
                    Username = options.ActorUsername,
                    Action = AdminGroupsAction,
                    Detail = detail.Length > 2000 ? detail[..2000] : detail,
                });
                await db.SaveChangesAsync(token);
                notes.Add($"oidc: held back for {name}: {string.Join(", ", held.Select(g => $"\"{DockRules.Text(g, 300) ?? "(a name that can't be shown)"}\""))}. " +
                    $"It finds the same people as a group mapping that waits for an Admin, so it gives nobody its level until you allow it under Admin > Single sign-on > {name}.");
            }

            return notes;
        };
    }

    private static string HeldTooText(string providerId, IEnumerable<string> held) =>
        $"{providerId}: held back, because they match what a held-back group mapping matches: {string.Join(", ", held)}";

    public const string HeldChanged = "Settings that decide who gets admin rights changed meanwhile, so nothing was saved. Try again to see what this would do now.";

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);

    /// <summary>A provider's saved settings and whether it has a stored client secret, read together.</summary>
    public static Task<(OidcProviderSettings Stored, bool HasSecret)> SavedProviderAsync(IServiceScopeFactory scopes, string providerId, CancellationToken cancellationToken) =>
        InScopeAsync(scopes, (db, services) => HomePort.Web.Homepage.SettingsSnapshot.ReadAsync(db, async () => (
            await services.GetRequiredService<SettingsStore>().GetToRepairAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(providerId), cancellationToken),
            await services.GetRequiredService<SecretStore>().ExistsAsync(OidcProviderSettings.SecretName(providerId), cancellationToken)), cancellationToken));

    /// <summary>Makes a new Entra certificate (the old one stops working once Entra only knows the new one), Admins only.</summary>
    public static Task<string?> CreateEntraCertificateAsync(IServiceScopeFactory scopes, CurrentUser caller, CancellationToken cancellationToken) =>
        InScopeAsync(scopes, async (db, services) =>
        {
            if (!await IsAdminAsync(db, caller, Now(services), cancellationToken))
            {
                return AdminOnly;
            }

            services.GetRequiredService<EntraCertificate>().Create();
            return (string?)null;
        });

    /// <summary>
    /// Removes a single sign-on link. Anyone may remove their own, but not their last way to sign in; only Admins
    /// someone else's. Directory and import records stay. The account's username and email stop counting for automatic
    /// linking. The providers' discovery documents and client secret files are read (or taken from the cache) before the
    /// write transaction, so the last-way check knows which other links work. Sessions signed in with it end too, the
    /// caller's included. For their own link <paramref name="confirmedStamp"/> is the account's security stamp when they
    /// confirmed it's them (<see cref="SignInProof"/>); without it nothing is removed. For another Admin's or Co-Admin's link
    /// the caller confirms it's them with <paramref name="code"/>, as on the Users page; <paramref name="asks"/> hears when they have to first.
    /// </summary>
    public static async Task<string?> RemoveLinkAsync(
        IServiceScopeFactory scopes, CurrentUser caller, int linkId, CancellationToken cancellationToken, string? confirmedStamp = null, string? code = null,
        Action<ConfirmAsk>? asks = null)
    {
        var files = await SignInMethods.PrepareAsync(scopes, cancellationToken);
        return await InScopeAsync(scopes, (db, services) => InWriteLockAsync(db, async () =>
        {
            if (await CurrentGroupAsync(db, caller, Now(services), cancellationToken) is not { } group)
            {
                return NotAllowed;
            }

            var link = await db.ExternalLogins.Include(l => l.User).FirstOrDefaultAsync(l => l.Id == linkId, cancellationToken);
            if (link is null)
            {
                return null;
            }

            if (!ExternalLoginKinds.IsSso(link.Provider))
            {
                return NotSsoLink;
            }

            if (link.UserId != caller.Id && group != GroupLevels.Admin)
            {
                return AdminOnly;
            }

            if (link.UserId == caller.Id && (confirmedStamp is null || confirmedStamp != link.User!.SecurityStamp))
            {
                return ConfirmFirst;
            }

            if (link.UserId == caller.Id && GroupLevels.Allows(group, GroupLevels.CoAdmin) && await IsLastWayToConfirmAsync(services, caller, link.Provider, cancellationToken))
            {
                return "This is your last way to confirm changes that need a second step. Set up two-factor sign-in here first, then remove it.";
            }

            if (link.UserId == caller.Id &&
                !await SignInMethods.HasAnyAsync(services, link.User!, [link.Id], files, cancellationToken))
            {
                return LastSignInMethod;
            }

            if (link.UserId != caller.Id && await UserFormSave.GuardAdminAsync(
                    services, caller, link.UserId, code, () => Task.FromResult<AdminError?>(null), cancellationToken) is { } unconfirmed)
            {
                if (unconfirmed.Ask is { } ask)
                {
                    asks?.Invoke(ask);
                }

                return unconfirmed.Message;
            }

            db.ExternalLogins.Remove(link);
            // Removing a link is explicit: the next sign-in with the provider mustn't link the account again by its
            // name or email, so those are no longer trusted for that (only an explicit link brings it back).
            link.User!.IdentifiersTrusted = false;
            link.User.RotateSecurityStamp();
            AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "user.links-removed", $"{AdminAudit.Describe("User", link.User.Id, link.User.Username)}: {link.Provider}");
            await db.SaveChangesAsync(cancellationToken);
            await LinkedSignIns.EndSessionsAsync(db, link.UserId, link.Provider, cancellationToken);
            return null;
        }, cancellationToken));
    }

    /// <summary>Whether removing the caller's link to it would leave them nothing to confirm the strongest changes with (<see cref="ConfirmNeed.SecondStep"/>).</summary>
    private static async Task<bool> IsLastWayToConfirmAsync(IServiceProvider services, CurrentUser caller, string providerId, CancellationToken cancellationToken)
    {
        var status = await StepUp.StatusAsync(services, caller, cancellationToken);
        // One that can't be used right now is still one.
        var ways = status.CanConfirm.Select(p => p.Id).Concat(status.NotNow.Select(p => p.Id)).ToList();
        return status is { Required: true, HasCode: false } && ways.Count > 0 && ways.All(id => id == providerId);
    }

    private static async Task<bool> IsAdminAsync(HomePortDb db, CurrentUser caller, DateTime now, CancellationToken cancellationToken) =>
        await CurrentGroupAsync(db, caller, now, cancellationToken) == GroupLevels.Admin;

    // Each change gets its own scope: an admin page lives as long as its connection, and a long-lived context would
    // keep stale tracked rows. The settings and secret stores in the scope share its HomePortDb, so one transaction
    // covers all of them.
    private static async Task<T> InScopeAsync<T>(IServiceScopeFactory scopes, Func<HomePortDb, IServiceProvider, Task<T>> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider);
    }

    // Serializable makes SQLite start with BEGIN IMMEDIATE (the same pattern as AdminWrite): the write lock is taken
    // before the caller and the stored settings are read, so nobody else's save can land between the check and this one.
    private static async Task<string?> InWriteLockAsync(HomePortDb db, Func<Task<string?>> change, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        using var watch = new RepairWatch(db);
        try
        {
            var error = await change();
            if (error is null)
            {
                await watch.SettleAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return error;
        }
        catch (DamagedSettingsException)
        {
            return AdminWrite.Damaged.Message;
        }
    }

    // As above, and refused when it would leave no Admin a way to sign in, or stop a provider people are sent to.
    private static Task<string?> KeepingAWayInAsync(
        HomePortDb db, IServiceProvider services, SecretFiles files, Func<Task<string?>> change, CancellationToken cancellationToken) =>
        InWriteLockAsync(db, async () => (await SignInMethods.KeepAnAdminWayInAsync(
            services, files, async () => await change() is { } refused ? Invalid(refused) : null, cancellationToken))?.Message, cancellationToken);

    // Before the write lock, since a file can be slow; and only for an Admin, who may name one.
    private static async Task<SecretFiles> FileOfAsync(
        HomePortDb db, IServiceProvider services, CurrentUser caller, string providerId, OidcProviderSettings submitted, CancellationToken cancellationToken) =>
        await IsAdminAsync(db, caller, Now(services), cancellationToken)
            ? await SignInMethods.PrepareSaveAsync(services, cancellationToken, (providerId, submitted))
            : SecretFiles.UnknownCount;

    private static DateTime Now(IServiceProvider services) => services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

    private static bool KnownClientAuth(string providerId, string? clientAuth) =>
        clientAuth is OidcProviderSettings.AuthNotChosen or OidcProviderSettings.AuthSecret or OidcProviderSettings.AuthNone ||
        (clientAuth == OidcProviderSettings.AuthCertificate && OidcPresets.Find(providerId)?.IsEntra == true);
    private static string DescribeGlobal(OidcSettings settings) =>
        $"Single sign-on: {OnOff(settings.Enabled)}; new accounts: {OnOff(settings.AutoCreateUsers)}; " +
        $"link existing accounts: {OnOff(settings.LinkExistingUsers)}; group mappings: {(settings.GroupMappings ?? []).Count}";

    private static string OnOff(bool on) => on ? "on" : "off";

    private static bool GrantsAdminGroups(OidcSettings settings) =>
        (settings.DefaultGroupId is { } group && GroupLevels.Allows(group, GroupLevels.CoAdmin)) ||
        (settings.GroupMappings ?? []).Values.Any(id => GroupLevels.Allows(id, GroupLevels.CoAdmin));

    private static bool SameTargets(OidcSettings stored, OidcSettings submitted) =>
        stored.DefaultGroupId == submitted.DefaultGroupId && SameMappings(stored.GroupMappings, submitted.GroupMappings);

    // Everything PrivilegeChanged looks at, copied from what's stored.
    private static void KeepAccess(OidcSettings stored, OidcSettings submitted)
    {
        submitted.Enabled = stored.Enabled;
        submitted.AutoCreateUsers = stored.AutoCreateUsers;
        submitted.LinkExistingUsers = stored.LinkExistingUsers;
        submitted.DefaultGroupId = stored.DefaultGroupId;
        submitted.GroupClaim = stored.GroupClaim;
        submitted.GroupMappingMode = stored.GroupMappingMode;
        submitted.UpdateGroupsOnLogin = stored.UpdateGroupsOnLogin;
        submitted.GroupMappings = stored.GroupMappings is null ? null : new(stored.GroupMappings);
    }

    /// <summary>Whether saving <paramref name="submitted"/> changes who may sign in or which group they get, so an Admin confirms it.</summary>
    internal static bool PrivilegeChanged(OidcSettings stored, OidcSettings submitted) =>
        stored.Enabled != submitted.Enabled ||
        stored.AutoCreateUsers != submitted.AutoCreateUsers ||
        stored.LinkExistingUsers != submitted.LinkExistingUsers ||
        stored.DefaultGroupId != submitted.DefaultGroupId ||
        stored.GroupClaim != submitted.GroupClaim ||
        stored.GroupMappingMode != submitted.GroupMappingMode ||
        stored.UpdateGroupsOnLogin != submitted.UpdateGroupsOnLogin ||
        !SameMappings(stored.GroupMappings, submitted.GroupMappings);

    private static bool SameMappings(Dictionary<string, int>? a, Dictionary<string, int>? b)
    {
        a ??= [];
        b ??= [];
        // Of two spellings of one name the first counts, so their order does too.
        return a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var id) && id == pair.Value) &&
            GroupMapper.Table(a) is var counts && GroupMapper.Table(b).All(pair => counts[pair.Key] == pair.Value);
    }
}
