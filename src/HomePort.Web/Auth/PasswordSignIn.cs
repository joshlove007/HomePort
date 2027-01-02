using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Users.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

internal enum SignInStatus
{
    Success,
    Failed,
    LockedOut,

    /// <summary>The right two-factor code, but it was used already. Not a guess, so it doesn't count towards the lockout.</summary>
    CodeUsed,
}

/// <summary>The outcome of a password check. <see cref="Created"/> is true for a directory account HomePort just created.</summary>
internal sealed record PasswordCheck(SignInStatus Status, User? User = null, string? Method = null, bool Created = false)
{
    /// <summary>The account's security stamp when the password was checked; the sign-in only completes while it still holds.</summary>
    public string? Stamp { get; init; }

    /// <summary>When an Active Directory sign-in said the password expires (UTC); the session keeps it for the portal's banner.</summary>
    public DateTime? PasswordExpires { get; init; }

    /// <summary>
    /// It failed because only the directory may check this password and it didn't answer. For the signed-in owner
    /// (<see cref="Users.OwnerConfirmation"/>); the sign-in page doesn't tell strangers.
    /// </summary>
    public bool DirectoryDown { get; init; }

    public static PasswordCheck Failed { get; } = new(SignInStatus.Failed);

    public static PasswordCheck LockedOut { get; } = new(SignInStatus.LockedOut);
}

/// <summary>
/// Password sign-in as the sign-in page and <c>POST /api/v2/login</c> share it: rate limit, the backends chosen by
/// <see cref="LdapSettings.Mode"/> (docs/spec/auth-and-sso.md §2.1), two-factor codes, then the session and the
/// signed-in hooks.
/// </summary>
internal sealed partial class PasswordSignIn(
    HomePortDb db,
    SettingsStore settingsStore,
    SecretStore secrets,
    LdapDirectory ldap,
    SignInThrottle throttle,
    SignInHooks hooks,
    TimeProvider time,
    IServiceScopeFactory scopes,
    ILogger<PasswordSignIn> logger)
{
    public const string LocalMethod = "local";
    public const string LdapMethod = DirectoryIdentity.Provider;

    // A directory whose mappings can't be read doesn't count there, so this is a way in that doesn't need it.
    private async Task<bool> HasOtherWayInAsync(User user, SecretFiles? files, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return files is not null && await SignInMethods.HasAnyAsync(scope.ServiceProvider, user, [], files, cancellationToken);
    }

    public Task<SigninSettings> GetSettingsAsync(CancellationToken cancellationToken) =>
        settingsStore.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);

    /// <summary>The secret holding a user's TOTP secret (base32), as the importer writes it.</summary>
    public static string TotpSecretName(int userId) => IdentityProtectionNames.HomePort.TotpSecret(userId);

    /// <summary>
    /// Two-factor sign-in is on when a TOTP secret is stored, even one that can no longer be decrypted: that account
    /// must not fall back to a password alone.
    /// </summary>
    public Task<bool> HasTwoFactorAsync(User user, CancellationToken cancellationToken) =>
        secrets.ExistsAsync(TotpSecretName(user.Id), cancellationToken);

    /// <summary>
    /// Whether codes from the user's authenticator app can be checked: the stored TOTP secret decrypts and is base32.
    /// When it isn't, <see cref="CheckTwoFactorAsync"/> only takes recovery codes.
    /// </summary>
    public async Task<bool> CanCheckTotpCodesAsync(User user, CancellationToken cancellationToken) =>
        Totp.IsUsableSecret(await secrets.GetAsync(TotpSecretName(user.Id), cancellationToken));

    /// <summary>Longest user name or email accepted; anything longer is refused before any lookup.</summary>
    public const int MaxNameLength = 256;

    /// <summary>Longest password accepted, so nobody can make the server hash megabytes.</summary>
    public const int MaxPasswordLength = 1024;

    /// <summary>
    /// Organizr lower-cases user names before any check (it only skips that for Emby backends, which HomePort doesn't
    /// have). Only ASCII letters change, matching how the database compares names (SQLite NOCASE) and <see cref="SameUsername"/>.
    /// </summary>
    public static string NormalizeUsername(string? username) => DirectoryIdentity.NormalizeName(username);

    /// <summary>What a failed sign-in, and the sign-in page, say while <see cref="SettingsUnreadableAsync"/>.</summary>
    public const string SettingsUnreadable =
        "Most passwords don't work here right now, because HomePort can't read some of its sign-in settings. An admin has to repair them first.";

    /// <summary>Whether damaged settings keep passwords from working: the directory's, or who HomePort takes its people from.</summary>
    public async Task<bool> SettingsUnreadableAsync(CancellationToken cancellationToken) =>
        (await settingsStore.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Damaged ||
        (await ShipDirectory.ShipMode.IsUnreadableAsync(db, cancellationToken) && await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken));

    /// <summary>
    /// Checks a user name (or principal name, or primary email address) and password. Doesn't sign in:
    /// call <see cref="CompleteAsync"/> after any two-factor check. Every failure counts towards the lockout of the
    /// account, however it was named. The directory is asked with the account's own user name once the typed name found
    /// it, so the bind, the directory link and the lockout are the same whichever name was typed.
    /// The Local account (<see cref="LocalAccount"/>) is an unknown name here: it signs in at its own page. Only its own
    /// session, <paramref name="signedInAs"/>, may check its password (the lock screen, confirming a change).
    /// </summary>
    public async Task<PasswordCheck> CheckPasswordAsync(
        HttpContext http, SigninSettings settings, string? username, string? password, CancellationToken cancellationToken, int? signedInAs = null)
    {
        var ip = ClientIp(http);
        if ((username?.Length ?? 0) > MaxNameLength || (password?.Length ?? 0) > MaxPasswordLength)
        {
            // Oversized input never reaches the database, the directory or the hasher, and shares one throttle key.
            return throttle.IsLockedOut(ip, SignInThrottle.InvalidInputKey)
                ? PasswordCheck.LockedOut
                : await FailAsync(ip, SignInThrottle.InvalidInputKey, null, settings, cancellationToken);
        }

        var name = NormalizeUsername(username);
        var local = name.Length == 0 ? null : await FindUserAsync(name, cancellationToken, signedInAs);
        var account = local is null ? SignInThrottle.AccountKey(name) : SignInThrottle.AccountKey(local.Id);
        if (throttle.IsLockedOut(ip, account))
        {
            return PasswordCheck.LockedOut;
        }

        // While HomePort follows SHIP only the Local account has a password here, the directory's included.
        if (name.Length == 0 || string.IsNullOrEmpty(password) || (local?.IsLocalAccount != true && await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken)))
        {
            // As long as the Local account's, whose password is checked.
            LocalPasswords.SpendTimeAsIfVerifying(password ?? string.Empty);
            return await FailAsync(ip, account, local, settings, cancellationToken);
        }

        // The directory checks the account's own user name when the typed name found one (a principal name or address the
        // directory wouldn't take after the configured prefix), else what was typed (someone signing in for the first time).
        var loginName = local is null ? name : NormalizeUsername(local.Username);

        // What the account looked like before the (slow) directory bind: a password reset or sign-out-everywhere that
        // commits meanwhile makes this sign-in stale.
        var (loadedId, loadedHash, loadedStamp) = (local?.Id, local?.PasswordHash, local?.SecurityStamp);

        // One snapshot of the directory settings for the whole sign-in: the bind, the issuer of any link and the account
        // checks all refer to the same directory, even if an admin changes the settings meanwhile.
        var directory = await settingsStore.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var directorySignIn = directory.UsedForSignIn && local?.DirectorySignInDisabled != true
            ? await ldap.SignInAsync(directory, loginName, password, cancellationToken)
            : null;
        // The directory may have taken a while, and HomePort may follow SHIP by now: then its answer changes nothing here.
        if (directorySignIn is not null && local?.IsLocalAccount != true && await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
        {
            return await FailAsync(ip, account, local, settings, cancellationToken);
        }

        if (directorySignIn?.Person is { } person)
        {
            DirectoryPhoto.Remember(http, person);
            var issuer = DirectoryIssuer(directory);
            var subject = DirectorySubject(loginName);
            var groups = directory.Groups.InUse ? DirectoryGroupMapper.Decide(directory.Groups, person.Groups) : null;
            // Two first sign-ins can race to create the account or the link; the loser reloads and checks the winner's.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var linkedTo = await LinkedUserAsync(issuer, subject, cancellationToken);
                if (local is null && linkedTo is not null)
                {
                    // Linked, but there was no account when this name was looked up before the bind: another first
                    // sign-in for it may have created both meanwhile. Look again; it's checked like any existing account.
                    local = await FindUserAsync(name, cancellationToken);
                    account = local is null ? account : SignInThrottle.AccountKey(local.Id);
                }

                try
                {
                    if (local is null && linkedTo is null)
                    {
                        // A new account needs a group the mapping vouches for when "no match" means "no sign-in".
                        if (groups is { Outcome: DirectoryGroupOutcome.Deny } || (groups is { Outcome: DirectoryGroupOutcome.Unreadable } && directory.Groups.DenyWhenNoMatch))
                        {
                            return await DenyByGroupsAsync(null, groups.Outcome, cleared: false, cancellationToken);
                        }

                        var group = groups is null ? null : await DirectoryGroupSync.TargetAsync(db, directory.Groups, groups, cancellationToken);
                        var values = IdentityValues.FromDirectory(person, directory.Attributes, directory.AttributeDefaults);
                        var (created, outcome) = await CreateDirectoryUserAsync(
                            name, password, issuer, subject, values?.Email is { } mapped ? mapped.Value : person.Email, group, cancellationToken);
                        if (created is not null)
                        {
                            await SyncDirectoryAttributesAsync(created, issuer, subject, values, cancellationToken);
                            await DirectoryObjectIds.RecordAsync(scopes, created.Id, created.SecurityStamp, person.DirectoryObjectId, logger, cancellationToken);
                            return await AcceptAsync(
                                new PasswordCheck(SignInStatus.Success, created, LdapMethod, Created: true) { PasswordExpires = directorySignIn.PasswordExpires }, cancellationToken);
                        }

                        if (outcome == CreateOutcome.Collision)
                        {
                            break;
                        }

                        // Someone else created this name meanwhile: check theirs like any existing account.
                        local = await FindUserAsync(name, cancellationToken);
                        account = local is null ? account : SignInThrottle.AccountKey(local.Id);
                        continue;
                    }

                    if (local is null)
                    {
                        LogDirectoryMatchRefused(logger, null, linkedTo);
                        Audit(null, "signin.directory-refused", "the directory accepted this name, but it isn't linked to this account");
                        break;
                    }

                    // Compared against what was read before the bind, unless this account only appeared since (a race).
                    var readBeforeBind = local.Id == loadedId;
                    var managed = groups is not null && DirectoryGroupSync.Manages(local, subject);
                    // Before the write, since it may ask the providers.
                    var files = managed && groups!.Outcome == DirectoryGroupOutcome.Deny && directory.Groups.Unreadable && local.GroupId == GroupLevels.Admin
                        ? await SignInMethods.PrepareAsync(scopes, cancellationToken)
                        : null;
                    if (managed && groups!.Outcome == DirectoryGroupOutcome.Deny &&
                        await DirectoryGroupSync.RefuseAsync(
                            db, local.Id, new IdentityLink(LdapMethod, issuer, subject), readBeforeBind ? loadedStamp : null, readBeforeBind ? loadedHash : null,
                            time.GetUtcNow().UtcDateTime, logger, cancellationToken,
                            otherWayIn: directory.Groups.Unreadable ? () => HasOtherWayInAsync(local, files, cancellationToken) : null) is var refusal && refusal != DirectoryRefusal.LastAdminKept)
                    {
                        return await DenyByGroupsAsync(local, groups.Outcome, cleared: refusal == DirectoryRefusal.Refused, cancellationToken);
                    }

                    // No local copy of the password for someone the mapping makes an Admin or Co-Admin (§9 item 11).
                    var mappedGroup = managed ? await DirectoryGroupSync.TargetAsync(db, directory.Groups, groups!, cancellationToken) : null;
                    var result = await UseExistingAccountAsync(
                        local, password, issuer, subject, readBeforeBind ? loadedHash : null, readBeforeBind ? loadedStamp : null,
                        keepLocalCopy: mappedGroup is not { } mappedTo || mappedTo > GroupLevels.CoAdmin, cancellationToken);
                    switch (result)
                    {
                        case DirectoryOutcome.Accepted:
                            await SyncDirectoryAttributesAsync(
                                local, issuer, subject, IdentityValues.FromDirectory(person, directory.Attributes, directory.AttributeDefaults), cancellationToken);
                            await DirectoryObjectIds.RecordAsync(scopes, local.Id, local.SecurityStamp, person.DirectoryObjectId, logger, cancellationToken);
                            if (groups is not null)
                            {
                                // Under the stamp this sign-in checked the password with: a reset committed meanwhile wins.
                                await SyncDirectoryGroupsAsync(local, new IdentityLink(LdapMethod, issuer, subject), local.SecurityStamp, directory.Groups, groups, cancellationToken);
                            }

                            return await AcceptAsync(new PasswordCheck(SignInStatus.Success, local, LdapMethod) { PasswordExpires = directorySignIn.PasswordExpires }, cancellationToken);
                        case DirectoryOutcome.Blocked:
                            return await FailAsync(ip, account, local, settings, cancellationToken);
                    }

                    LogDirectoryMatchRefused(logger, local.Id, linkedTo);
                    Audit(local, "signin.directory-refused", "the directory accepted this name, but it isn't linked to this account");
                    break;
                }
                catch (DbUpdateException exception)
                {
                    // A unique link or name another sign-in just took: reload and check again once; after that give up
                    // on the directory for this attempt (the mode decides whether the local password may still work).
                    db.ChangeTracker.Clear();
                    local = await FindUserAsync(name, cancellationToken);
                    account = local is null ? account : SignInThrottle.AccountKey(local.Id);
                    if (attempt > 0)
                    {
                        LogDirectoryLinkFailed(logger, exception, local?.Id);
                    }
                }
            }
        }

        // "external" means the directory only, even when it's switched off or has no servers: fail closed.
        if (local is null ? directory.Mode == LdapSettings.External : !await directory.LocalPasswordWorksAsync(db, local, cancellationToken))
        {
            // As long as where a password is checked, so the answer doesn't tell whose could work.
            LocalPasswords.SpendTimeAsIfVerifying(password);
            return (await FailAsync(ip, account, local, settings, cancellationToken)) with { DirectoryDown = directorySignIn is { Status: LdapBindStatus.Unreachable } };
        }

        if (local is null)
        {
            LocalPasswords.SpendTimeAsIfVerifying(password);
            return await FailAsync(ip, account, null, settings, cancellationToken);
        }

        // While "no match means no sign-in" is on, the directory decides for its accounts: the local copy of their password
        // only stands in when the directory couldn't be reached (an old password the directory now refuses must not work).
        if (directorySignIn is { Status: not LdapBindStatus.Unreachable } && directory.Groups is { InUse: true, DenyWhenNoMatch: true } &&
            local.AuthSource == LdapMethod && !await DirectoryGroupSync.IsLastActiveAdminAsync(db, local, cancellationToken))
        {
            LocalPasswords.SpendTimeAsIfVerifying(password);
            return await FailAsync(ip, account, local, settings, cancellationToken);
        }

        if (!LocalPasswords.Verify(local, password, out var needsRehash) || local.Disabled || local.Locked)
        {
            return await FailAsync(ip, account, local, settings, cancellationToken);
        }

        // The directory refused this password, so a saved copy of an earlier one mustn't stand in for it: that copy is only
        // for when the directory can't be reached. A password set on purpose still works.
        if (directorySignIn is { Refused: true } &&
            await DirectoryPasswordCopy.IsAsync(db, local, token => DirectoryMayHaveAsync(directory, loginName, token), cancellationToken))
        {
            if (!await DirectoryGroupSync.IsLastActiveAdminAsync(db, local, cancellationToken))
            {
                Audit(local, "signin.stale-password-refused", "the directory refused this password, so the saved copy of an earlier directory password didn't sign them in");
                return await FailAsync(ip, account, local, settings, cancellationToken);
            }

            Audit(local, "ldap.lastAdminKept",
                "The directory refused this password, but this is the last active Admin, so the saved copy may sign them in. Set a new password for them, or make another account Admin.");
        }

        // The bcrypt -> PBKDF2 upgrade only lands on the hash it was checked against; a reset meanwhile refuses this one.
        if (needsRehash && !await WriteHashAsync(local, LocalPasswords.Hash(local, password), rotateStamp: false, local.PasswordFromDirectory, cancellationToken))
        {
            return await FailAsync(ip, account, local, settings, cancellationToken);
        }

        return await AcceptAsync(new PasswordCheck(SignInStatus.Success, local, LocalMethod), cancellationToken);
    }

    /// <summary>
    /// Checks a TOTP code (or one of the recovery codes, which is then used up) for <paramref name="user"/>. Each TOTP
    /// step and each recovery code works once, even for requests racing each other. A wrong code counts towards the
    /// lockout like a wrong password. When the stored secret can't be decrypted or isn't valid base32, only recovery codes work.
    /// A code is only used up while the account's security stamp is still <paramref name="expectedStamp"/> (the one the
    /// password was checked under), so a password reset or "sign out everywhere" committed meanwhile refuses it.
    /// </summary>
    public async Task<SignInStatus> CheckTwoFactorAsync(HttpContext http, SigninSettings settings, User user, string? code, string expectedStamp, CancellationToken cancellationToken)
    {
        var ip = ClientIp(http);
        var account = SignInThrottle.AccountKey(user.Id);
        if (throttle.IsLockedOut(ip, account))
        {
            return SignInStatus.LockedOut;
        }

        if (await UseCodeAsync(user, code, expectedStamp, cancellationToken) is var used and not SignInStatus.Failed)
        {
            return used;
        }

        var status = (await FailAsync(ip, account, user, settings, cancellationToken)).Status;
        return status == SignInStatus.LockedOut ? SignInStatus.LockedOut : SignInStatus.Failed;
    }

    /// <summary>
    /// Uses up a TOTP or recovery code, as <see cref="CheckTwoFactorAsync"/> describes, without its lockout: <see cref="SignInStatus.Failed"/>
    /// when it isn't right. The caller limits how often that may be tried.
    /// </summary>
    public async Task<SignInStatus> UseCodeAsync(User user, string? code, string expectedStamp, CancellationToken cancellationToken)
    {
        var secret = await secrets.GetAsync(TotpSecretName(user.Id), cancellationToken);
        if (string.IsNullOrEmpty(secret))
        {
            // The account has two-factor sign-in but its secret is unreadable (keys lost or replaced): no TOTP code can
            // be checked, so it never falls back to the password alone. Recovery codes still work.
            LogUnreadableTotpSecret(logger, user.Id);
            Audit(user, "signin.2fa-unreadable", "the stored TOTP secret can't be decrypted; an admin must reset two-factor sign-in");
            await db.SaveChangesAsync(cancellationToken);
        }
        else if (!Totp.IsUsableSecret(secret))
        {
            // Decrypts, but isn't base32 (an odd import, say): same as unreadable, only recovery codes work.
            LogMalformedTotpSecret(logger, user.Id);
            Audit(user, "signin.2fa-malformed", "the stored TOTP secret isn't valid base32; an admin must reset two-factor sign-in");
            await db.SaveChangesAsync(cancellationToken);
        }
        else if (Totp.Match(secret, code, time.GetUtcNow(), user.TotpLastStep) is { } step && await ConsumeStepAsync(user, step, expectedStamp, cancellationToken))
        {
            return SignInStatus.Success;
        }
        // Read again: another request may have used the same code a moment ago.
        else if (Totp.WasUsed(secret, code, time.GetUtcNow(), await db.Users.Where(u => u.Id == user.Id && u.SecurityStamp == expectedStamp)
                     .Select(u => u.TotpLastStep).FirstOrDefaultAsync(cancellationToken)))
        {
            return SignInStatus.CodeUsed;
        }

        if (await ConsumeRecoveryCodeAsync(user, code, expectedStamp, cancellationToken))
        {
            Audit(user, "signin.recovery-code", null);
            await db.SaveChangesAsync(cancellationToken);
            return SignInStatus.Success;
        }

        return SignInStatus.Failed;
    }

    /// <summary>
    /// Starts the session (remembered for <see cref="SigninSettings.RememberMeDays"/>, otherwise one day; new directory
    /// accounts are always remembered) and runs the signed-in hooks with the password, for SSO into other apps.
    /// The account's security stamp must still be the one the password (<see cref="PasswordCheck.Stamp"/>) or the
    /// two-factor challenge (<paramref name="requiredStamp"/>) was checked under: it is read again once the session
    /// exists, and on a mismatch (a password reset, sign-out-everywhere, block or 2FA change committed meanwhile) that
    /// session is revoked at once and false returned. <paramref name="code"/> is the second step just checked, if any.
    /// </summary>
    public async Task<bool> CompleteAsync(
        HttpContext http, SigninSettings settings, PasswordCheck check, string password, bool remember, CancellationToken cancellationToken, string? requiredStamp = null, string? code = null)
    {
        var user = check.User ?? throw new InvalidOperationException("Only a successful check can complete a sign-in.");
        var method = check.Method ?? LocalMethod;
        var lifetime = remember || check.Created ? settings.RememberedLifetime : TimeSpan.FromDays(1);
        var session = await Sessions.StartAsync(http, user, lifetime, passwordExpires: check.PasswordExpires,
            describe: session => Oidc.SignInProof.Began(session, user, session.Created, code));

        // A password reset or "sign out everywhere" may have committed after the password or code was checked: re-read
        // the stamp now that the session exists, so whatever revoked sessions then can't have missed this one.
        var expectedStamp = requiredStamp ?? check.Stamp ?? user.SecurityStamp;
        if (await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken) != expectedStamp ||
            !await ShipDirectory.ShipMode.MayFinishAsync(db, user, null, null, cancellationToken))
        {
            await db.Sessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
            await http.SignOutAsync(AuthSetup.Scheme);
            http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
            LogStampChangedDuringSignIn(logger, user.Id);
            return false;
        }

        user.LastLogin = time.GetUtcNow().UtcDateTime;
        // The session's id goes with the entry, so the security alerts check this sign-in's own browser and network.
        Audit(user, method == LocalAccount.Method ? LocalAccount.UsedAction : "signin.ok", $"method={method} ip={ClientIp(http)}{Https.EdgeRequests.LocalNote(http)}", session.Id);
        await db.SaveChangesAsync(cancellationToken);
        throttle.RecordSuccess(SignInThrottle.AccountKey(user.Id), SignInThrottle.AccountKey(user.Username));
        try
        {
            await Https.HomeSignInProofs.NoteAsync(http, user, method, cancellationToken);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or DbUpdateException or System.Text.Json.JsonException)
        {
            // Nobody is kept out over it, least of all here.
            LogHomeSignInNotKept(logger, exception);
        }

        await hooks.RunSignedInAsync(new SignInEvent(http, user, method, password, new Dictionary<string, string>()), cancellationToken);
        LogSignedIn(logger, user.Id, method);
        return true;
    }

    // Only one request can move the last used step forward to this step; the other one loses.
    private async Task<bool> ConsumeStepAsync(User user, long step, string expectedStamp, CancellationToken cancellationToken)
    {
        var changed = await db.Users
            .Where(u => u.Id == user.Id && u.SecurityStamp == expectedStamp && (u.TotpLastStep == null || u.TotpLastStep < step))
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpLastStep, step), cancellationToken);
        if (changed != 1)
        {
            return false;
        }

        SyncTracked(user, nameof(User.TotpLastStep), step);
        return true;
    }

    // Compare-and-swap on the stored list: if another request used a code meanwhile, start again from the new list.
    private async Task<bool> ConsumeRecoveryCodeAsync(User user, string? code, string expectedStamp, CancellationToken cancellationToken)
    {
        var stored = user.TotpRecoveryCodes;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Totp.UseRecoveryCode(stored, code) is not { } remaining)
            {
                return false;
            }

            var changed = await db.Users
                .Where(u => u.Id == user.Id && u.SecurityStamp == expectedStamp && u.TotpRecoveryCodes == stored)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpRecoveryCodes, remaining), cancellationToken);
            if (changed == 1)
            {
                SyncTracked(user, nameof(User.TotpRecoveryCodes), remaining);
                return true;
            }

            stored = await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.TotpRecoveryCodes).FirstOrDefaultAsync(cancellationToken);
            SyncTracked(user, nameof(User.TotpRecoveryCodes), stored);
        }

        return false;
    }

    // ExecuteUpdate bypasses the change tracker; tell it the database already has this value.
    private void SyncTracked<T>(User user, string property, T value)
    {
        var entry = db.Entry(user).Property(property);
        entry.CurrentValue = value;
        entry.OriginalValue = value;
        entry.IsModified = false;
    }

    /// <summary>
    /// Whether the directory has someone by <paramref name="loginName"/>, under that name or the name it binds as, going
    /// by searches with the lookup account. Null when that can't be told (no lookup account, a DN as the bind name, a base
    /// DN below the domain root, a failed search). The lookup account must be able to see everyone who can sign in.
    /// </summary>
    private async Task<bool?> DirectoryMayHaveAsync(LdapSettings directory, string loginName, CancellationToken cancellationToken)
    {
        var bindName = directory.UserPrefix + loginName + directory.UserSuffix;
        // The lookup only searches the base DN, but people outside it can still bind.
        var domainRoot = directory.BaseDn.Split(',').All(part => part.TrimStart().StartsWith("dc=", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(directory.BindUsername) || bindName.Contains('=', StringComparison.Ordinal) || !domainRoot)
        {
            return null;
        }

        var unknown = false;
        foreach (var name in new[] { loginName, bindName }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var found = await ldap.LookUpAsync(directory, name, includePhoto: false, cancellationToken);
            if (found.Person is not null)
            {
                return true;
            }

            unknown |= found.Status != LdapBindStatus.Ok || found.LookupFailed;
        }

        return unknown ? null : false;
    }

    private async Task<User?> FindUserAsync(string name, CancellationToken cancellationToken, int? signedInAs = null) =>
        await AccountLookup.FindForSignInAsync(db, name, cancellationToken) is { } user && (!user.IsLocalAccount || user.Id == signedInAs) ? user : null;

    /// <summary>
    /// Copies what the directory says about the person who just signed in to their account (see <see cref="IdentitySync"/>),
    /// only through the link this sign-in used. A failure is logged and never affects the sign-in.
    /// </summary>
    private async Task SyncDirectoryAttributesAsync(User user, string issuer, string subject, IdentityValues? values, CancellationToken cancellationToken)
    {
        if (values is null)
        {
            return;
        }

        if (await IdentitySync.ApplyAsync(scopes, user.Id, LdapMethod, new IdentityLink(LdapMethod, issuer, subject), values, logger, cancellationToken) is { } snapshot)
        {
            IdentitySync.Refresh(db, user, snapshot);
        }
    }

    /// <summary>
    /// Gives a directory account the group the directory group mapping says (<see cref="DirectoryGroupSync"/>), in a scope
    /// of its own like the attribute sync, so a failed write never touches this sign-in's changes. A failure is logged and
    /// the account keeps its group.
    /// </summary>
    private async Task SyncDirectoryGroupsAsync(
        User user, IdentityLink link, string expectedStamp, DirectoryGroupSettings settings, DirectoryGroupDecision decision, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var own = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            if (await DirectoryGroupSync.ApplyAsync(own, settings, user.Id, link, expectedStamp, decision, time.GetUtcNow().UtcDateTime, logger, cancellationToken) is { } change)
            {
                SyncTracked(user, nameof(User.GroupId), change.To);
                // A promotion ends every earlier session; this sign-in's starts under the new stamp.
                SyncTracked(user, nameof(User.SecurityStamp), change.Stamp);
                if (change.PasswordCleared)
                {
                    SyncTracked<string?>(user, nameof(User.PasswordHash), null);
                    SyncTracked<bool?>(user, nameof(User.PasswordFromDirectory), null);
                }
            }
        }
        catch (Exception exception) when (exception is DbUpdateException or System.Data.Common.DbException)
        {
            LogGroupSyncFailed(logger, exception, user.Id);
        }
    }

    /// <summary>
    /// Refuses a directory sign-in the group mapping doesn't allow. The password was right, so it doesn't count towards the
    /// lockout, and it's final: with "both", the local copy of the directory password mustn't get them in instead (an
    /// existing account's copy and sessions are already gone, <see cref="DirectoryGroupSync.RefuseAsync"/>).
    /// </summary>
    private async Task<PasswordCheck> DenyByGroupsAsync(User? user, DirectoryGroupOutcome outcome, bool cleared, CancellationToken cancellationToken)
    {
        LogDeniedByGroups(logger, user?.Id);
        Audit(user, "signin.directory-denied", outcome == DirectoryGroupOutcome.Unreadable
            ? "the directory groups of a new account couldn't be read, and sign-in needs a group mapping to match"
            : !cleared ? "no directory group mapping matches, and sign-in needs one to"
            : "no directory group mapping matches, and sign-in needs one to; local password copy removed and sessions ended");
        await db.SaveChangesAsync(cancellationToken);
        return PasswordCheck.Failed;
    }

    /// <summary>
    /// Identifies the configured directory (its servers and base DN), so a directory link only counts for the directory
    /// that made it. Pointing the settings at another server gives a different issuer.
    /// </summary>
    internal static string DirectoryIssuer(LdapSettings directory) => DirectoryIdentity.Issuer(directory.Hosts, directory.UseSsl, directory.BaseDn);

    /// <summary>The name the directory accepted, as stored in a directory link (<see cref="ExternalLogin.Subject"/>).</summary>
    internal static string DirectorySubject(string normalizedName) => DirectoryIdentity.Subject(normalizedName);

    /// <summary>
    /// An Admin or Co-Admin account is only reached through the directory with its primary directory link: it is a
    /// directory account, the directory name is its own user name, and that name is linked to it in this directory.
    /// Links are only ever made from the user name (or at creation), never from an email match.
    /// </summary>
    private static bool IsPrimaryDirectoryLink(User user, bool byUsername, int? linkedTo) =>
        user.AuthSource == LdapMethod && byUsername && linkedTo == user.Id;

    /// <summary>
    /// Whether <paramref name="subject"/> (a directory link's) is the account's own user name: compared in the link's form,
    /// normalized and cut to the column's length (<see cref="DirectorySubject"/>), so a name longer than a link holds
    /// still matches its own link.
    /// </summary>
    internal static bool IsOwnDirectoryName(string username, string subject) =>
        SameUsername(DirectorySubject(NormalizeUsername(username)), subject);

    /// <summary>User names compare like the database does (SQLite NOCASE): case-insensitive for ASCII letters only.</summary>
    internal static bool SameUsername(string username, string name)
    {
        if (username.Length != name.Length)
        {
            return false;
        }

        for (var i = 0; i < username.Length; i++)
        {
            char a = username[i], b = name[i];
            if (a != b && !(char.IsAsciiLetter(a) && char.IsAsciiLetter(b) && (a | 0x20) == (b | 0x20)))
            {
                return false;
            }
        }

        return true;
    }

    private enum DirectoryOutcome
    {
        Accepted,
        Refused,
        Blocked,
    }

    /// <summary>
    /// A directory sign-in to an existing account, after the bind, as one serialized write (SQLite <c>BEGIN IMMEDIATE</c>):
    /// the account is read again, so a promotion, block, password reset or sign-out-everywhere that committed during
    /// the bind applies. <see cref="DirectoryOutcome.Refused"/> when the directory name may not reach this account (linked
    /// elsewhere, or an Admin/Co-Admin without its primary link): the mode decides whether the local password may still
    /// work. <see cref="DirectoryOutcome.Blocked"/> when it's disabled, locked or changed since it was read before the bind
    /// (<paramref name="loadedHash"/>/<paramref name="loadedStamp"/>, when it was).
    /// </summary>
    private async Task<DirectoryOutcome> UseExistingAccountAsync(
        User local, string password, string issuer, string subject, string? loadedHash, string? loadedStamp, bool keepLocalCopy, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        await db.Entry(local).ReloadAsync(cancellationToken);
        if (db.Entry(local).State == EntityState.Detached)
        {
            return DirectoryOutcome.Refused;
        }
        if (local.DirectorySignInDisabled || await ShipDirectory.ShipMode.FollowsAsync(db, local, cancellationToken))
        {
            return DirectoryOutcome.Refused;
        }

        // The name the directory accepted belongs to the account it's linked to, never to another one that merely shares
        // it (as a user name or email); admin accounts additionally need it as their primary link. A self-registered
        // account is only reached through a link an admin made: anyone could have registered a directory name or email first.
        var linkedTo = await LinkedUserAsync(issuer, subject, cancellationToken);
        var byUsername = IsOwnDirectoryName(local.Username, subject);
        if ((linkedTo is not null && linkedTo != local.Id) ||
            (local.GroupId <= GroupLevels.CoAdmin && !IsPrimaryDirectoryLink(local, byUsername, linkedTo)) ||
            (local.AuthSource == SelfService.Registration.AuthSource && linkedTo != local.Id))
        {
            return DirectoryOutcome.Refused;
        }

        // Disabled and locked accounts don't sign in, and nothing about them changes. Neither does an account whose
        // password or sessions were reset while the directory was answering.
        if (local.Disabled || local.Locked ||
            (loadedStamp is not null && (local.PasswordHash != loadedHash || local.SecurityStamp != loadedStamp)))
        {
            return DirectoryOutcome.Blocked;
        }

        // Only the account's own user name links it; an email match signs in (as Organizr does) but links nothing.
        // An account has one directory link; one made under other servers moves to this directory (only an ordinary
        // account gets here without the link: admins need it already).
        if (linkedTo is null && byUsername)
        {
            await DirectoryPasswordCopy.ClassifyBeforeLinkAsync(db, local, cancellationToken);
            if (await db.ExternalLogins.FirstOrDefaultAsync(l => l.UserId == local.Id && l.Provider == LdapMethod, cancellationToken) is { } previous)
            {
                previous.Issuer = issuer;
                previous.Subject = subject;
                previous.Linked = time.GetUtcNow().UtcDateTime;
            }
            else
            {
                db.ExternalLogins.Add(NewLink(local, issuer, subject));
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        // Likewise only the account's own name refreshes its local password: someone else's directory password must not
        // become a way into this account once the directory is bypassed. Admin and Co-Admin hashes are never written
        // from a directory sign-in (docs/spec/auth-and-sso.md §9 item 11), and a password set on purpose stays (§9 item 20).
        if (keepLocalCopy && byUsername && local.GroupId > GroupLevels.CoAdmin &&
            (local.PasswordHash is null || await DirectoryPasswordCopy.IsAsync(db, local, _ => Task.FromResult<bool?>(null), cancellationToken)))
        {
            var same = LocalPasswords.Verify(local, password, out var needsRehash);
            var hash = !same || needsRehash ? LocalPasswords.Hash(local, password) : local.PasswordHash!;
            if ((!same || needsRehash || local.PasswordFromDirectory != true) &&
                !await WriteHashAsync(local, hash, rotateStamp: !same, fromDirectory: true, cancellationToken))
            {
                return DirectoryOutcome.Blocked;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return DirectoryOutcome.Accepted;
    }

    /// <summary>
    /// Replaces <paramref name="user"/>'s password hash, but only while the stored hash and security stamp are still the
    /// ones this sign-in read (so a reset that committed meanwhile wins). A different password also rotates the stamp
    /// (see <see cref="User.SecurityStamp"/>). False when the account changed and nothing was written.
    /// </summary>
    private async Task<bool> WriteHashAsync(User user, string newHash, bool rotateStamp, bool? fromDirectory, CancellationToken cancellationToken)
    {
        var (oldHash, oldStamp) = (user.PasswordHash, user.SecurityStamp);
        var newStamp = rotateStamp ? User.NewSecurityStamp() : oldStamp;
        var changed = await db.Users
            .Where(u => u.Id == user.Id && u.PasswordHash == oldHash && u.SecurityStamp == oldStamp)
            .ExecuteUpdateAsync(
                u => u.SetProperty(x => x.PasswordHash, newHash).SetProperty(x => x.PasswordFromDirectory, fromDirectory).SetProperty(x => x.SecurityStamp, newStamp),
                cancellationToken);
        if (changed != 1)
        {
            return false;
        }

        SyncTracked(user, nameof(User.PasswordHash), newHash);
        SyncTracked(user, nameof(User.PasswordFromDirectory), fromDirectory);
        SyncTracked(user, nameof(User.SecurityStamp), newStamp);
        return true;
    }

    /// <summary>A new directory account below Co-Admin keeps the directory password locally, for <c>both</c> (§2.1).</summary>
    private static void SetDirectoryPassword(User user, string password)
    {
        if (user.GroupId > GroupLevels.CoAdmin)
        {
            user.PasswordHash = LocalPasswords.Hash(user, password);
            user.PasswordFromDirectory = true;
        }
    }

    private ExternalLogin NewLink(User user, string issuer, string subject) =>
        new() { Provider = LdapMethod, Issuer = issuer, Subject = subject, User = user, Linked = time.GetUtcNow().UtcDateTime };

    private Task<int?> LinkedUserAsync(string issuer, string subject, CancellationToken cancellationToken) =>
        db.ExternalLogins
            .Where(l => l.Provider == LdapMethod && l.Issuer == issuer && l.Subject == subject)
            .Select(l => (int?)l.UserId)
            .FirstOrDefaultAsync(cancellationToken);

    private enum CreateOutcome
    {
        Created,
        Raced,
        Collision,
    }

    /// <summary>
    /// A new account for someone the directory accepted, in the default group, linked to this directory. Runs as one
    /// serialized write (SQLite <c>BEGIN IMMEDIATE</c>): the checks see exactly what the account is saved against.
    /// <see cref="CreateOutcome.Raced"/> when another sign-in just created this name or link (check that account instead);
    /// <see cref="CreateOutcome.Collision"/> when the name or the directory's email already belongs to another account
    /// as its user name or email, which is refused rather than creating a look-alike.
    /// </summary>
    private async Task<(User? User, CreateOutcome Outcome)> CreateDirectoryUserAsync(
        string name, string password, string issuer, string subject, string? directoryEmail, int? mappedGroup, CancellationToken cancellationToken)
    {
        var email = string.IsNullOrWhiteSpace(directoryEmail) || User.IsReservedEmail(directoryEmail) ? null : directoryEmail.Trim();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await db.Users.AnyAsync(u => u.Username == name, cancellationToken) || await LinkedUserAsync(issuer, subject, cancellationToken) is not null)
        {
            return (null, CreateOutcome.Raced);
        }

        // Looked at again inside the write: people come from SHIP only while HomePort follows it.
        if (await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
        {
            return (null, CreateOutcome.Collision);
        }

        // The name or the address is another account's user name, principal name or address.
        if (await AccountLookup.TakenByAsync(db, name, 0, cancellationToken) is not null ||
            (email is not null && await AccountLookup.TakenByAsync(db, email, 0, cancellationToken) is not null))
        {
            LogDirectoryCollision(logger);
            Audit(null, "signin.directory-collision", "the directory accepted a new name whose name or email already belongs to another account; not created");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (null, CreateOutcome.Collision);
        }

        var defaultGroup = mappedGroup ?? await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;
        var user = new User
        {
            Username = name,
            Email = email ?? CompatKeys.RandomString(10) + "@placeholder.eml",
            GroupId = defaultGroup,
            Created = time.GetUtcNow().UtcDateTime,
            AuthSource = LdapMethod,
            // The directory vouches for this name and email.
            IdentifiersTrusted = true,
        };
        SetDirectoryPassword(user, password);
        db.Users.Add(user);
        db.ExternalLogins.Add(NewLink(user, issuer, subject));
        await db.SaveChangesAsync(cancellationToken);
        // Names the account and the group it starts in (a group mapping may make it an Admin), so the security alerts
        // and the overview follow it like any new account.
        db.AuditLog.Add(AdminAudit.CreatedAtSignIn(user, "from the LDAP directory", time.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogCreatedFromDirectory(logger, user.Id);
        return (user, CreateOutcome.Created);
    }

    private async Task<PasswordCheck> AcceptAsync(PasswordCheck check, CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        return check with { Stamp = check.User?.SecurityStamp };
    }

    private async Task<PasswordCheck> FailAsync(string? ip, string account, User? user, SigninSettings settings, CancellationToken cancellationToken)
    {
        var lockedNow = throttle.RecordFailure(ip, account, settings, out var locked);
        // Only name real accounts: a mistyped "user name" is sometimes a password.
        Audit(user, "signin.failed", $"ip={ip}");
        // Each lockout as what it locked: an address locked out (or a failure that couldn't be counted) isn't pinned on
        // whichever account was tried last.
        if (locked.HasFlag(SignInLock.Account))
        {
            Audit(user, SecurityAlerts.AuditAlerts.LockoutAction, $"ip={ip} {SecurityAlerts.AuditAlerts.LockedAccount}");
        }

        if (locked.HasFlag(SignInLock.Address) || locked.HasFlag(SignInLock.Untracked))
        {
            Audit(null, SecurityAlerts.AuditAlerts.LockoutAction, $"ip={ip} {SecurityAlerts.AuditAlerts.LockedAddress}");
        }

        await db.SaveChangesAsync(cancellationToken);
        LogFailed(logger, user?.Id, ip);
        return lockedNow ? PasswordCheck.LockedOut : PasswordCheck.Failed;
    }

    private void Audit(User? user, string action, string? detail, string? sessionId = null) =>
        db.AuditLog.Add(new AuditEntry
        {
            Time = time.GetUtcNow().UtcDateTime,
            UserId = user is { Id: > 0 } ? user.Id : null,
            Username = user?.Username,
            Action = action,
            Detail = detail,
            SessionId = sessionId,
        });

    internal static string? ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    [LoggerMessage(EventId = 400, Level = LogLevel.Information, Message = "User {UserId} signed in ({Method})")]
    private static partial void LogSignedIn(ILogger logger, int userId, string method);

    [LoggerMessage(EventId = 401, Level = LogLevel.Information, Message = "Sign-in failed (user {UserId}) from {Ip}")]
    private static partial void LogFailed(ILogger logger, int? userId, string? ip);

    [LoggerMessage(EventId = 402, Level = LogLevel.Information, Message = "Created user {UserId} for a directory sign-in")]
    private static partial void LogCreatedFromDirectory(ILogger logger, int userId);

    [LoggerMessage(EventId = 403, Level = LogLevel.Warning, Message = "User {UserId} has two-factor sign-in but its TOTP secret can't be decrypted (were the Data Protection keys replaced?). Only recovery codes work until an admin resets it.")]
    private static partial void LogUnreadableTotpSecret(ILogger logger, int userId);

    [LoggerMessage(EventId = 408, Level = LogLevel.Warning, Message = "User {UserId} has two-factor sign-in but its TOTP secret isn't valid base32. Only recovery codes work until an admin resets it.")]
    private static partial void LogMalformedTotpSecret(ILogger logger, int userId);

    [LoggerMessage(EventId = 404, Level = LogLevel.Warning, Message = "The directory accepted a sign-in that matches account {UserId} but is linked to {LinkedUserId} (or the account is an admin without this directory link); refused")]
    private static partial void LogDirectoryMatchRefused(ILogger logger, int? userId, int? linkedUserId);

    [LoggerMessage(EventId = 405, Level = LogLevel.Warning, Message = "The directory accepted a new name, but its name or email already belongs to another account; no account was created")]
    private static partial void LogDirectoryCollision(ILogger logger);

    [LoggerMessage(EventId = 407, Level = LogLevel.Warning, Message = "Couldn't save the directory link for user {UserId}; the directory sign-in was refused")]
    private static partial void LogDirectoryLinkFailed(ILogger logger, Exception exception, int? userId);

    [LoggerMessage(EventId = 406, Level = LogLevel.Warning, Message = "User {UserId}'s security stamp changed during sign-in (password reset, sign out everywhere, block or 2FA change); the new session was revoked")]
    private static partial void LogStampChangedDuringSignIn(ILogger logger, int userId);

    [LoggerMessage(EventId = 773, Level = LogLevel.Warning, Message = "Couldn't apply the directory group mapping to user {UserId}; they keep their group")]
    private static partial void LogGroupSyncFailed(ILogger logger, Exception exception, int userId);

    [LoggerMessage(EventId = 774, Level = LogLevel.Information, Message = "Directory sign-in refused for user {UserId}: no directory group mapping matches")]
    private static partial void LogDeniedByGroups(ILogger logger, int? userId);

    [LoggerMessage(EventId = 777, Level = LogLevel.Warning, Message = "Couldn't remember this sign-in at the server's own address")]
    private static partial void LogHomeSignInNotKept(ILogger logger, Exception exception);
}
