using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Settings;

namespace HomePort.Web.Auth;

/// <summary>
/// What Admin &gt; Sign-in saves for an Admin: how passwords are checked and sessions work, the directory, its CA and the
/// Organizr API key. The person confirms it's them first (<see cref="Confirmation"/>, <see cref="SignInProof"/>), since all of
/// it decides who gets in. The sign-in page's wording doesn't ask. Run inside the caller's write transaction.
/// </summary>
internal static class SigninSettingsAdmin
{
    private const string Purpose = "signin-settings-code";

    public static AdminError AdminsOnly { get; } = new(StatusCodes.Status403Forbidden, "Only admins can do that.");

    /// <summary>Whether <paramref name="form"/> changes more than what the sign-in page says.</summary>
    /// <param name="bindPassword">As typed: masked keeps the stored one, empty clears it.</param>
    public static bool NeedsProof(
        SigninSettings stored, SigninSettings form, LdapSettings storedLdap, LdapSettings ldap, string? bindPassword, bool hasBindPassword)
    {
        var wording = Copy(stored);
        wording.CopyPageTextFrom(form);
        wording.OrganizrCookieHostOnlySince = form.OrganizrCookieHostOnlySince;
        // Those two have pages of their own.
        var directory = Copy(ldap);
        (directory.Attributes, directory.Groups) = (storedLdap.Attributes, storedLdap.Groups);
        return stored.Damaged || storedLdap.Damaged || !Same(wording, form) || !Same(directory, storedLdap) || ChangesSecret(bindPassword, hasBindPassword);
    }

    private static bool ChangesSecret(string? submitted, bool stored) =>
        !SecretStore.KeepsStored(submitted) && (stored || !string.IsNullOrEmpty(submitted));

    /// <summary>Saves the page's form. <paramref name="moved"/> hears how many directory accounts went to the new address.</summary>
    /// <param name="files">From <see cref="SignInMethods.PrepareSaveAsync"/>, before the write lock.</param>
    /// <param name="reenter">What to say when the stored lookup password may not go to the new servers.</param>
    public static async Task<AdminError?> SaveAsync(
        AdminCall call, SigninSettings form, LdapSettings ldap, string? bindPassword, string? code, string reenter, Action<int> moved, CancellationToken cancellationToken, SecretFiles? files = null)
    {
        var damaged = (await call.Services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Damaged;
        var left = 0;
        var error = await SignInMethods.KeepAnAdminWayInAsync(call.Services, files ?? SecretFiles.UnknownCount,
            async () => await SaveFormAsync(call, form, ldap, bindPassword, code, reenter, moved, count => left = count, cancellationToken) is { } refused ? refused
                // The directory would refuse its Admins at their next sign-in, so one of them has to have another way in.
                : ldap is { UsedForSignIn: true, Groups.Unreadable: true } && !await SignInMethods.AnyAdminCanAsync(call.Services, files ?? SecretFiles.UnknownCount, cancellationToken) ? GroupsFirst
                : null,
            cancellationToken, named: call.Allows(AgentScopes.Read));
        // The form shows "directory only" then, without a directory: nobody can tell any more how it was.
        return !damaged || error is not { Code: SignInMethods.NoAdminLeftCode } ? error
            : ldap is { Mode: LdapSettings.External, UsedForSignIn: false } ? error with { Message = ChooseAgain }
            : ldap.UsedForSignIn && left > 0 ? error with { Message = AnotherDirectory }
            : error;
    }

    public static AdminError GroupsFirst { get; } = new(StatusCodes.Status409Conflict,
        "Not saved: HomePort can't read the directory groups, so no Admin could sign in through the directory. First set them again under Admin > Sign-in > Directory groups, or set up the Local account under Admin > Single sign-on > Local account.",
        Code: "signin.groups-first");

    public const string AnotherDirectory =
        "Not saved: the accounts here are linked to a directory with other servers or another base DN, so no Admin could sign in with this one. " +
        "First save it with the servers and base DN it had. If it has moved, change them after that.";

    public const string ChooseAgain =
        "Not saved: HomePort can't read how passwords were checked, and with only the directory and no server nobody could sign in. Choose how passwords are checked again, and set up the directory if you use one.";

    /// <summary>Saves only what the sign-in page says, which a Co-Admin may change too.</summary>
    public static Task<AdminError?> SavePageTextAsync(IServiceProvider services, SigninSettings form, SecretFiles files, CancellationToken cancellationToken) =>
        SignInMethods.KeepAnAdminWayInAsync(services, files, async () =>
        {
            var settings = services.GetRequiredService<SettingsStore>();
            var stored = await settings.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
            stored.CopyPageTextFrom(form);
            await settings.SaveAsync(SigninSettings.Section, stored, cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>
    /// Whether passwords would go to the directory less safely with <paramref name="after"/>: no LDAPS or StartTLS any more, no
    /// certificate check, or a directory without one of the two that's new or starts to check passwords.
    /// </summary>
    internal static bool LessProtected(LdapSettings before, LdapSettings after)
    {
        return CredentialBindings.WeakensTls(LdapSettings.Section, TlsChanges.Stored(before), TlsChanges.Stored(after)) ||
            (Open(after) && (!Open(before) || (after.UsedForSignIn && !before.UsedForSignIn)));

        static bool Open(LdapSettings ldap) => ldap.IsConfigured && (!ldap.VerifyCertificate || (!ldap.UseStartTls && !ldap.Endpoints().UseSsl));
    }

    /// <summary>
    /// Whether another directory decides whose password counts with <paramref name="after"/>: other servers, port or base DN,
    /// other names sent to it, or one that starts to check passwords.
    /// </summary>
    internal static bool ChangesWhoSignsIn(LdapSettings before, LdapSettings after) =>
        after.UsedForSignIn && (!before.UsedForSignIn || PasswordSignIn.DirectoryIssuer(before) != PasswordSignIn.DirectoryIssuer(after) ||
            before.UserPrefix != after.UserPrefix || before.UserSuffix != after.UserSuffix);

    /// <summary>What the page asks before it saves <paramref name="form"/>, or null (<see cref="QuestionAsync(IServiceProvider, LdapSettings, LdapSettings, string?, CancellationToken)"/>).</summary>
    public static async Task<string?> QuestionAsync(IServiceScopeFactory scopes, LdapSettings form, string? bindPassword, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var stored = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (stored.Damaged)
        {
            // Nobody signs in through the directory now, so this asks about everybody the save lets back in.
            form = Copy(form);
            form.Groups = (await settings.GetToRepairAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Groups;
        }

        return await QuestionAsync(scope.ServiceProvider, stored, form, bindPassword, cancellationToken);
    }

    /// <summary>
    /// Who gets admin rights when the directory's settings become <paramref name="form"/>, or null
    /// (<see cref="DirectoryGroups.DirectoryGroupsAdmin.GivesAdminRightsAsync"/>). The page and the admin API ask the same.
    /// </summary>
    /// <param name="bindPassword">As typed: masked or null keeps the stored one, empty clears it.</param>
    public static async Task<string?> QuestionAsync(
        IServiceProvider services, LdapSettings stored, LdapSettings form, string? bindPassword, CancellationToken cancellationToken)
    {
        var after = Copy(form);
        // Those two have pages of their own; the save keeps what they saved.
        (after.Attributes, after.Groups) = (stored.Attributes, stored.Damaged ? form.Groups : stored.Groups);
        return ChangesSecret(bindPassword, await services.GetRequiredService<SecretStore>().ExistsAsync(LdapSettings.BindPasswordSecret, cancellationToken)) || !Same(Comparable(stored), Comparable(after))
            ? await DirectoryGroups.DirectoryGroupsAdmin.GivesAdminRightsAsync(services.GetRequiredService<HomePortDb>(), stored, after, cancellationToken)
            : null;

        // The page writes several servers as one each, where an import may have left them in one text.
        static LdapSettings Comparable(LdapSettings ldap)
        {
            var copy = Copy(ldap);
            copy.Hosts = [.. ldap.Hosts.SelectMany(hosts => hosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];
            return copy;
        }
    }

    private static async Task<AdminError?> SaveFormAsync(
        AdminCall call, SigninSettings form, LdapSettings ldap, string? bindPassword, string? code, string reenter, Action<int> moved, Action<int> left, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return AdminsOnly;
        }

        var settings = call.Services.GetRequiredService<SettingsStore>();
        var secrets = call.Services.GetRequiredService<SecretStore>();
        var storedLdap = await settings.GetToRepairAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (!await Components.Admin.SigninSettingsPage.MayKeepBindPasswordAsync(settings, secrets, ldap, bindPassword, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, reenter);
        }

        var stored = await settings.GetToRepairAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        if (NeedsProof(stored, form, storedLdap, ldap, bindPassword, await secrets.ExistsAsync(LdapSettings.BindPasswordSecret, cancellationToken)) &&
            await SignInChanges.ConfirmAsync(call, new Confirmation(code), Purpose, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (call.IsToken && LessProtected(storedLdap, ldap))
        {
            return SignInChanges.PersonOnly("Only a person lets HomePort talk to the directory without TLS, or without checking its certificate, on the Sign-in page.");
        }

        // An import can leave it empty, or as Organizr had it, while no directory is used.
        ldap.Mode = ldap.ModeInUse;
        var oldIssuer = PasswordSignIn.DirectoryIssuer(storedLdap);
        // The attribute and group mappings have their own pages (User attributes, Directory groups); keep what they saved.
        ldap.Attributes = storedLdap.Attributes;
        ldap.Groups = storedLdap.Groups;
        // When the Organizr cookie stopped going to other hosts: older copies stay in browsers until their sessions end (DockSites).
        form.OrganizrCookieHostOnlySince = !form.OrganizrCookieHostOnly ? null
            : stored is { OrganizrCookieHostOnly: true, OrganizrCookieHostOnlySince: { } since } ? since
            : call.Time.GetUtcNow().UtcDateTime;
        SettingsRepair.Audit(call.Db, call.Caller, call.Time, SigninSettings.Section, stored);
        SettingsRepair.Audit(call.Db, call.Caller, call.Time, LdapSettings.Section, storedLdap,
            (storedLdap.LdapsTurnedOn && ldap.UseSsl ? "; LDAPS switched on, since nobody can tell whether it was" : null) +
            (storedLdap.GroupsLost ? "; until its directory groups are set again, nobody they don't name signs in through the directory" : null));
        await settings.SaveWholeAsync(SigninSettings.Section, form, cancellationToken);
        // Weaker TLS is audited on its own (no values), for the security alerts.
        TlsChanges.AuditIfWeakened(call.Db, call.Caller, call.Time, LdapSettings.Section, storedLdap.TlsBefore(), ldap);
        await settings.SaveWholeAsync(LdapSettings.Section, ldap, cancellationToken);
        await secrets.ApplyAsync(LdapSettings.BindPasswordSecret, bindPassword, cancellationToken);
        var (issuer, now) = (PasswordSignIn.DirectoryIssuer(ldap), call.Time.GetUtcNow().UtcDateTime);
        if (storedLdap.Damaged)
        {
            // What's put together for a repair isn't the address the links were made with, so they're asked themselves.
            var (count, stay) = await DirectoryLinks.MoveToRepairedAsync(call.Db, issuer, now, cancellationToken);
            moved(count);
            left(stay);
        }
        else
        {
            moved(await DirectoryLinks.MoveToIssuerAsync(call.Db, oldIssuer, issuer, now, cancellationToken));
        }

        return null;
    }

    /// <summary>Makes a new Organizr API key, which <paramref name="made"/> hears; it's shown once. As for an API token, one confirmation makes one key.</summary>
    public static async Task<AdminError?> NewApiKeyAsync(AdminCall call, string? code, Action<string> made, CancellationToken cancellationToken) =>
        call.Caller.GroupId != GroupLevels.Admin ? AdminsOnly : await SignInProof.GuardAsync(call, ConfirmGroup.SignIn, code, Purpose, async () =>
        {
            made(await call.Services.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(cancellationToken));
            AdminAudit.Add(call.Db, call.Caller, call.Time, AuditAlerts.ApiKeyAction, "New API key generated");
            await call.Db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>
    /// Stores the CA that directory servers are checked against, or removes it (<paramref name="upload"/> null).
    /// <paramref name="problem"/> hears why a stored one can't be used yet.
    /// </summary>
    public static async Task<AdminError?> SaveCaAsync(AdminCall call, byte[]? upload, string? code, Action<string> problem, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return AdminsOnly;
        }

        if (await new Confirmation(code).RequireAsync(call, ConfirmGroup.SignIn, Purpose, cancellationToken) is { } refused)
        {
            return refused;
        }

        var authority = call.Services.GetRequiredService<LdapCertificateAuthority>();
        if (upload is null)
        {
            authority.Remove();
        }
        else
        {
            var (saved, error) = await authority.SaveAsync(upload, cancellationToken);
            if (!saved)
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, error!);
            }

            if (error is not null)
            {
                problem(error);
            }
        }

        AdminAudit.Add(call.Db, call.Caller, call.Time, "ldap.ca", upload is null ? "LDAP CA certificate removed" : "LDAP CA certificate uploaded");
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    private static bool Same<T>(T a, T b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
}
