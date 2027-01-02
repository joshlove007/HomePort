using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// What one scan of the audit log works with, and where the alerts it finds go. Failed sign-in and lockout alerts are
/// collected in <see cref="FailureAlerts"/> first, so a flood becomes one alert (<see cref="AuditAlerts.RaiseFailures"/>).
/// </summary>
internal sealed record ScanContext(HomePortDb Db, SecurityAlertSettings Settings, FailedSignInCounter Failures, Action<SecurityAlert> Raise, SecurityAlertState State)
{
    /// <summary>Set when an entry changed what <see cref="State"/> remembers (the admins, the gate), so it's saved.</summary>
    public bool StateChanged { get; set; }

    public List<SecurityAlert> FailureAlerts { get; } = [];

    /// <summary>New email addresses of Admins and Co-Admins, for one alert per who changed them (<see cref="AuditAlerts.RaiseEmailChanges"/>).</summary>
    public List<AuditEntry> EmailChanges { get; } = [];

    /// <summary>Sections whose weaker TLS an entry already alerted on, so the watcher's comparison doesn't again.</summary>
    public HashSet<string> TlsAlerted { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Turns audit entries into alerts. It reads only the action, who did it, the time and HomePort's own parts of the detail
/// (an id, <c>ip=</c>, "on"/"off", a gated app's host as the gate checked it); the detail itself never goes into an alert, since it can hold names people typed.
/// Whether an account is an Admin or Co-Admin is read from <see cref="SecurityAlertState.Admins"/> as the entries
/// before it left it, so a lockout or two-factor change is judged by the account's role at that moment.
/// </summary>
internal static partial class AuditAlerts
{
    /// <summary>Written by the sign-in when failures lock an account or address out (<c>PasswordSignIn</c>).</summary>
    public const string LockoutAction = "signin.blocked";

    /// <summary>In a lockout's detail: the account's own limit was reached.</summary>
    public const string LockedAccount = "locked=account";

    /// <summary>In a lockout's detail: the address's limit was reached; the entry names no account.</summary>
    public const string LockedAddress = "locked=address";

    /// <summary>Written when a plan is made (<c>PlansAdmin.CreateAsync</c>); by a token, its Via is <c>api:&lt;id&gt;</c>.</summary>
    public const string PlansCreatedAction = "plan.create";

    /// <summary>Written when an admin generates a new API key.</summary>
    public const string ApiKeyAction = "config.apikey";

    /// <summary>Written when an admin stages a backup restore for the next start (<c>BackupsAdmin.StageAsync</c>).</summary>
    public const string RestoreStagedAction = "database.restore.staged";

    /// <summary>Written by the start that applied a staged restore (<c>BackupsAdmin.AuditOutcomeAsync</c>).</summary>
    public const string RestoreAppliedAction = "database.restore";

    // The source's name as HomePort checked it (its kind and install id), from AdminAudit.Describe.
    private static string? SourceIn(string? detail) => SourceForm().Match(detail ?? string.Empty) is { Success: true } match ? match.Value : null;

    [GeneratedRegex("[a-z]{1,16}://[0-9a-f]{32}", RegexOptions.CultureInvariant)]
    private static partial Regex SourceForm();

    public static async Task ClassifyAsync(ScanContext scan, AuditEntry entry, CancellationToken cancellationToken)
    {
        switch (entry.Action)
        {
            case "signin.failed":
                FailedSignIn(scan, entry);
                break;
            case LockoutAction:
                Lockout(scan, entry);
                break;
            case "signin.ok" or "signin.oidc" when entry.UserId is { } userId:
                await NewDeviceAsync(scan, entry, userId, cancellationToken);
                break;
            case Auth.ShipDirectory.ShipFollower.HeldAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "Many people would lose access because of SHIP",
                    $"That looks like a mistake in SHIP. {entry.Detail}. Whoever SHIP disabled or deleted is already shut out. The others keep what they have until an Admin says yes. " +
                    "Check SHIP, then approve or leave them on Admin > Single sign-on > Users and groups from SHIP.",
                    entry.Time, "ship-directory:held", entry.Username)
                { Always = true, Subjects = [entry.Detail ?? string.Empty], NameAgain = true });
                break;
            case Auth.ShipDirectory.ShipFollower.MatchAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "Is this the same person in SHIP?",
                    $"{entry.Detail}. A user name can belong to somebody new, so nobody gets that account until an Admin says it's the same person, " +
                    "on Admin > Single sign-on > Users and groups from SHIP.",
                    entry.Time, "ship-directory:match", entry.Username)
                { Always = true, Subjects = [entry.Detail ?? string.Empty], NameAgain = true });
                break;
            case Auth.ShipDirectory.ShipSwitch.OnAction or Auth.ShipDirectory.ShipSwitch.OffAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, $"Users and groups from SHIP turned {(entry.Action == Auth.ShipDirectory.ShipSwitch.OnAction ? "on" : "off")}",
                    $"{By(entry)} changed where HomePort gets its people and levels from. {entry.Detail} If that wasn't planned, check Admin > Single sign-on > Users and groups from SHIP.",
                    entry.Time, "ship-directory:switch", entry.Username)
                { Always = true, Subjects = [$"turning it {(entry.Action == Auth.ShipDirectory.ShipSwitch.OnAction ? "on" : "off")}"], NameAgain = true });
                break;
            case Auth.ShipDirectory.ShipSync.FailedAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "HomePort can't read SHIP",
                    $"HomePort hasn't been able to read people and groups from SHIP for a while, so someone disabled there can still use HomePort. {entry.Detail} " +
                    "See Admin > Single sign-on > Users and groups from SHIP.",
                    entry.Time, "ship-directory:failed", entry.Username)
                { Always = true, Subjects = [entry.Detail ?? string.Empty], NameAgain = true });
                break;
            case Auth.ShipDirectory.ShipSync.FrozenAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "A HomePort level doesn't follow SHIP completely",
                    $"{entry.Detail}. Whoever had the level through that keeps it for now, because it may be a mistake in SHIP. If it was taken out on purpose, " +
                    "say so on Admin > Single sign-on > Users and groups from SHIP.",
                    entry.Time, "ship-directory:frozen:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.LocalAccount.UsedAction:
                // Every time: it's for emergencies, so nobody should be surprised to hear about it.
                scan.Raise(new SecurityAlert(SecurityEvent.NewDevice, "The Local account signed in",
                    $"{Name(entry.Username)}, HomePort's emergency Admin account, signed in from {AddressWords(IpOf(entry.Detail))}. If that wasn't you, end its " +
                    "sessions on Admin > Users and set the account up again.",
                    entry.Time, "local-account:used:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username, IpOf(entry.Detail))
                { Always = true, Privileged = true });
                break;
            case Auth.LocalAccount.WrongCodeAction:
                scan.Raise(new SecurityAlert(SecurityEvent.FailedSignIns, "Someone knows the Local account's password",
                    $"The right password for {Name(entry.Username)} was entered from {AddressWords(IpOf(entry.Detail))}, but with a code that was wrong or used already. If that wasn't you, set the " +
                    "Local account up again with a new password.",
                    entry.Time, "local-account:code", entry.Username, IpOf(entry.Detail))
                { Always = true, Privileged = true });
                break;
            case Auth.LocalAccount.RenewedAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "The Local account was set up again",
                    $"{By(entry)} gave HomePort's emergency Admin account a new password, authenticator and recovery codes. The old ones stopped working. " +
                    "If this wasn't planned, set it up again yourself.",
                    entry.Time, "protection-off:local-account:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.LocalAccount.PasswordAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "The Local account got a new password",
                    $"{By(entry)} changed the password of HomePort's emergency Admin account. The old one stopped working; its authenticator and recovery codes stay. " +
                    "If this wasn't planned, set it up again on Admin > Single sign-on > Local account.",
                    entry.Time, "protection-off:local-account:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.LocalAccount.DeletedAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "The Local account was deleted",
                    $"{By(entry)} deleted {Name(DescribedAccount(entry.Detail)?.Name)}, HomePort's emergency Admin account. There's no way in any more when single sign-on doesn't work. " +
                    "If this wasn't planned, set up a new one on Admin > Single sign-on > Local account.",
                    entry.Time, "protection-off:local-account:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                // It's an Admin less, as with any other account.
                await AdminChangeAsync(scan, entry, notify: false, cancellationToken);
                break;
            case "user.2fa.off":
                await TwoFactorOffAsync(scan, entry, UserIdIn(entry.Detail) ?? entry.UserId, cancellationToken);
                break;
            case "user.2fa.reset":
                await TwoFactorOffAsync(scan, entry, ResetUserId(entry.Detail), cancellationToken);
                break;
            case "user.2fa.on" when IsPrivileged(scan, UserIdIn(entry.Detail) ?? entry.UserId):
                // A new code can confirm sensitive actions, so whoever holds an admin's session could set one up.
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, $"Two-factor sign-in set up for admin {Name(DescribedAccount(entry.Detail)?.Name ?? entry.Username ?? "someone")}",
                    $"{By(entry)} set up a HomePort two-factor code. It can now confirm sensitive actions. If that wasn't them, " +
                    "reset their two-factor sign-in on Admin > Users and end their sessions.",
                    entry.Time, "protection-off:2fa-on:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.RecoveryCodes.RenewedAction when IsPrivileged(scan, UserIdIn(entry.Detail)):
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, $"New recovery codes for admin {Name(DescribedAccount(entry.Detail)?.Name)}",
                    $"{By(entry)} made new recovery codes. Each gets past two-factor sign-in once; the old ones stopped working. If that wasn't them, " +
                    "end their sessions and reset their two-factor sign-in on Admin > Users, or set the Local account up again.",
                    entry.Time, "protection-off:2fa-codes:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;

            case AdminEmailChanges.Action:
                scan.EmailChanges.Add(entry);
                break;
            case "user.password-reset" or SelfService.PasswordRecovery.ResetAction when IsPrivileged(scan, UserIdIn(entry.Detail)):
                PasswordReset(scan, entry);
                break;
            case "user.create" or "user.update" or "invite.redeem" or "user.delete":
                var wasAdmin = IsPrivileged(scan, UserIdIn(entry.Detail));
                // The alert about a new Admin names what the same entry changed.
                if (!await AdminChangeAsync(scan, entry, notify: true, cancellationToken) && wasAdmin)
                {
                    PasswordReset(scan, entry);
                }

                break;
            case "gate.proxy":
                GateChange(scan, entry, notify: true);
                break;
            case TlsChanges.Action:
                TlsChange(scan, entry);
                break;
            case ApiKeyAction:
                ApiKey(scan, entry);
                break;
            case ApiTokens.ApiTokensAdmin.HighAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "High-risk API token made",
                    $"{By(entry)} made an API token with admin:high: for the next 24 hours it can make High-risk changes (sign-in, Admins, " +
                    "the gate) without anyone approving them. Revoke it on the API tokens page if this wasn't planned.",
                    entry.Time, "protection-off:admin-high:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username));
                break;
            case ApiTokens.ApiTokenTrust.OnAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "A token may apply without approval",
                    $"{By(entry)} let Rigging's API token change Rigging's apps and tabs without approval. Turn it off on the API " +
                    "tokens page if this wasn't planned.",
                    entry.Time, "protection-off:api-trust:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Logbook.LogbookSources.DisconnectedAction when SourceIn(entry.Detail) is { } source:
                // Always and each on its own: a token that was stolen mustn't be able to do this unseen, by using up the
                // source's alert limits first. Every one takes a source an Admin approved, so there can't be many.
                var app = Logbook.LogbookNotifier.AppName(Logbook.LogbookNotifier.KindOf(source));
                scan.Raise(new SecurityAlert(Logbook.LogbookNotifier.EventOf(Logbook.LogbookNotifier.KindOf(source)), $"{app} disconnected itself",
                    $"{app} ({Logbook.LogbookNotifier.Install(source)}) ended its own connection to HomePort's Logbook, so its events and alerts don't arrive here any more. " +
                    $"If nobody disconnected it in {app}, someone else may have its token: check {app}, then pair it again with a new token.",
                    entry.Time, "logbook:disconnected:" + entry.Id.ToString(CultureInfo.InvariantCulture))
                { Always = true, Privileged = true });
                break;
            case Auth.SignInChanges.ByTokenAction:
                await SignInByTokenAsync(scan, entry, cancellationToken);
                break;
            case ApiTokens.ApiTokensAdmin.WidenedAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "An API token's access was widened",
                    $"{By(entry)} gave an API token more permissions or allowed it from more networks. Check its settings on the API tokens page if this wasn't planned.",
                    entry.Time, "protection-off:token-widened:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case ApiTokens.ApiTokensAdmin.NeverExpiresAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "An API token never expires",
                    $"{By(entry)} made an API token that never expires. It only works from the networks it's limited to, but there until someone revokes it. " +
                    "Give it an end date or revoke it on the API tokens page if this wasn't planned.",
                    entry.Time, "protection-off:token-never-expires:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case ApiTokens.ApiTokenTrust.AppliedAction:
                // Fixed words and the token's number only: the entry holds names the token itself chose.
                scan.Raise(new SecurityAlert(SecurityEvent.TrustedChange, "Rigging made a change without approval",
                    $"API token {entry.Via?.Split(':')[^1]} changed Rigging's apps or tabs without approval; the audit log lists each " +
                    "change. If this wasn't planned, turn off \"Apply without approval\" or revoke the token on the API tokens page.",
                    entry.Time, "trusted-change:" + entry.Via, entry.Username)
                { By = ByToken(entry) });
                break;
            case "certificate.install":
                scan.Raise(new SecurityAlert(SecurityEvent.Certificate, "HomePort got a certificate for new names",
                    $"{CertificateBy(entry)} added a certificate to HomePort, or replaced one with one for other names. Check it on Admin > Gate > " +
                    "Certificates if this wasn't planned; the audit log has its names and fingerprint.",
                    entry.Time, "certificate:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case "certificate.renew":
                scan.Raise(new SecurityAlert(SecurityEvent.Certificate, "A HomePort certificate was renewed",
                    $"{CertificateBy(entry)} replaced one of HomePort's certificates with a new one for the same names. The audit log has its fingerprint.",
                    entry.Time, "certificate:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username));
                break;
            case Certificates.CertificateWatch.UnusableAction:
                // HomePort writes these itself: ids, host names and dates only.
                scan.Raise(new SecurityAlert(SecurityEvent.Certificate, "HomePort can't use a certificate",
                    $"{entry.Detail}. Add or replace it on Admin > Gate > Certificates.",
                    entry.Time, "certificate-unusable:" + entry.Id.ToString(CultureInfo.InvariantCulture))
                { Always = true });
                break;
            case Certificates.CertificateWatch.ExpiringAction:
                scan.Raise(new SecurityAlert(SecurityEvent.Certificate, "A HomePort certificate expires soon",
                    $"{entry.Detail}. Replace it on Admin > Gate > Certificates before then, or browsers refuse to open HomePort there.",
                    entry.Time, "certificate-expiring:" + entry.Id.ToString(CultureInfo.InvariantCulture))
                { Always = true });
                break;
            case SecurityAlertsAdmin.SourceOffAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "An app's alerts were switched off",
                    $"{By(entry)} stopped HomePort sending the alerts an app reports to the Logbook ({(entry.Detail ?? string.Empty).Replace("Switched off ", string.Empty, StringComparison.Ordinal)}). " +
                    "Its critical events are still sent. Turn it back on under Security alerts if this wasn't planned.",
                    entry.Time, "protection-off:source-off:" + (IsByToken(entry) ? entry.Via : entry.Id.ToString(CultureInfo.InvariantCulture)), entry.Username)
                { Always = true, Kinds = IsByToken(entry) ? [entry.Detail ?? string.Empty] : [], Subjects = [(entry.Detail ?? string.Empty).Replace("Switched off ", string.Empty, StringComparison.Ordinal)], NameAgain = true, By = ByToken(entry) });
                break;
            case ApiTokens.ApiTokensAdmin.HighExtendAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "High-risk API token extended",
                    $"{By(entry)} gave an API token with admin:high another 24 hours: it can make High-risk changes (sign-in, Admins, " +
                    "the gate) without anyone approving them. Revoke it on the API tokens page if this wasn't planned.",
                    entry.Time, "protection-off:admin-high:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username));
                break;
            // One alert each: a token waits before its next one (AddressSettings.TokenPause), and a plan's is approved by an Admin. What
            // comes of a change on trial (kept, undone, or given up for an Admin's) says nothing new.
            case Address.AddressChanges.UpdateAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "Address or network settings changed",
                    $"{await WhoAsync(scan, entry, cancellationToken)} changed HomePort's address and network settings (public address, trusted proxies, frames, cookies or names). " +
                    "The audit log says what. Change it back on Admin > Address and network if this wasn't planned.",
                    entry.Time, "protection-off:address:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Https.HttpsAdmin.UpdateAction or Https.HttpsAdmin.ResetAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "HomePort's own HTTPS changed",
                    $"{By(entry)} changed where HomePort answers on HTTPS itself. The audit log says how. Change it back on Admin > Gate > HTTPS if this wasn't planned.",
                    entry.Time, "protection-off:https:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.StepUpAdmin.WeakenAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "Confirming sensitive actions was loosened",
                    $"{By(entry)} changed how sensitive actions are confirmed, so they now ask for less than before. " +
                    "Change it back on Admin > Sign-in if this wasn't planned.",
                    entry.Time, "protection-off:stepup:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            // What a token did to single sign-on is in that change's own alert (SignInByTokenAsync): one alert for one change.
            case Auth.Oidc.OidcAdminActions.LinkAdminsAction or Auth.Oidc.OidcAdminActions.ProviderAction or Auth.Oidc.OidcAdminActions.AdminGroupsAction when IsByToken(entry):
                break;
            case Auth.Oidc.OidcAdminActions.LinkAdminsAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "Single sign-on may link admin accounts",
                    $"{By(entry)} let a single sign-on provider link admin accounts by itself ({entry.Detail}). Whoever controls a matching account " +
                    "there can now sign in as that admin. Turn it off on the provider's page if this wasn't planned.",
                    entry.Time, "protection-off:link-admins:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.Oidc.OidcAdminActions.ProviderAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "A sign-in provider was changed",
                    $"{By(entry)} changed a single sign-on provider ({entry.Detail}). Whoever controls a provider can sign in as the " +
                    "people linked to it. Check it on Admin > Single sign-on if this wasn't planned.",
                    entry.Time, "protection-off:oidc-provider:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.Oidc.OidcAccounts.LinkAction when IsPrivileged(scan, entry.UserId) && entry.Detail?.EndsWith(Auth.ShipDirectory.ShipAccountSignIn.ByShipsId, StringComparison.Ordinal) != true:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "A sign-in was linked to an admin",
                    $"A single sign-on account was linked to the admin account {Name(entry.Username ?? "someone")} ({entry.Detail}). It can sign in to it, " +
                    "and may confirm sensitive actions. If that wasn't them, remove it on the provider's page under Admin > Single sign-on and end their sessions.",
                    entry.Time, "protection-off:oidc-link:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case Auth.Oidc.OidcAdminActions.AdminGroupsAction:
                scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "Single sign-on may make Admins",
                    $"{By(entry)} changed single sign-on so that it makes people Admins or Co-Admins in a new way. " +
                    "Check the group mappings on Admin > Single sign-on if this wasn't planned.",
                    entry.Time, "protection-off:oidc-admin-groups:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username)
                { Always = true });
                break;
            case "config.update" when ConfigKeys(entry.Detail).Contains(ConfigUpdate.ApiKeyKey, StringComparer.OrdinalIgnoreCase):
                ApiKey(scan, entry);
                break;
            case PlansCreatedAction when entry.Via?.StartsWith("api:", StringComparison.Ordinal) == true:
                scan.Raise(new SecurityAlert(SecurityEvent.AgentPlan, "An agent asked for a change",
                    $"An API token of {Name(entry.Username)} made a plan. Nothing changes until an Admin approves it: review it on " +
                    "Admin > API tokens > Agent plans, and reject it if you didn't expect it.",
                    entry.Time, "agent-plan:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username));
                break;
            case Gate.Proxy.GateAdmin.PublicAction:
                scan.Raise(AppMadePublic(entry));
                break;
            case Gate.Proxy.GateAdmin.PublicPathsAction or Gate.Proxy.GateAdmin.MaybePublicPathsAction:
                scan.Raise(PathsMadePublic(entry));
                break;
            case Health.CredentialReminders.Action when Health.CredentialReminders.AlertText(entry.Detail) is { } due:
                scan.Raise(new SecurityAlert(SecurityEvent.CredentialDue, "A credential is due for renewal",
                    $"{due}. Make a new one where it comes from (the app, your mail provider, the directory), enter it in HomePort, then " +
                    "revoke or delete the old one. For an API token, make a new token on the API tokens page and update the script that " +
                    "uses it. The admin Overview lists everything that's due, with links.",
                    entry.Time, "credential-due:" + entry.Id.ToString(CultureInfo.InvariantCulture)));
                break;
            case "import.organizr":
                scan.Raise(new SecurityAlert(SecurityEvent.ImportRun, "Organizr import run",
                    $"{(entry.Username is null ? "The import command" : Name(entry.Username))} imported data from Organizr. Accounts, groups and " +
                    "settings may have changed: check the Users page and the audit log.",
                    entry.Time, "import", entry.Username)
                { By = entry.Username is null ? "the import command" : null });
                break;
            case RestoreStagedAction:
                scan.Raise(new SecurityAlert(SecurityEvent.BackupRestore, "Backup restore staged",
                    $"{By(entry)} staged a restore from a backup archive. At HomePort's next start, accounts, groups, passwords and settings go " +
                    "back to the archive's. Cancel it on the Backup & restore page if this wasn't planned.",
                    entry.Time, "restore:staged:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username));
                break;
            case RestoreAppliedAction:
                // Written by HomePort itself at the start that applied it; its entry names no one.
                scan.Raise(new SecurityAlert(SecurityEvent.BackupRestore, "Database restored from a backup",
                    "HomePort started with its database restored from a backup archive: accounts, groups, passwords and settings are now as " +
                    "they were in the archive. The audit log shows who staged it.",
                    entry.Time, "restore:applied:" + entry.Id.ToString(CultureInfo.InvariantCulture)));
                break;
        }
    }

    // Only Rigging's token can do this through the API; the token's own name is text someone typed.
    private static string CertificateBy(AuditEntry entry) =>
        entry.Via?.StartsWith("api:", StringComparison.Ordinal) == true ? $"Rigging (API token {entry.Via["api:".Length..]})" : By(entry);

    /// <summary>How long failed sign-ins count for, as the settings say.</summary>
    public static TimeSpan FailureWindow(SecurityAlertSettings settings) => TimeSpan.FromMinutes(Math.Clamp(settings.FailedSignInMinutes, 1, 24 * 60));

    /// <summary>
    /// Counts one failed sign-in for its account (when it names one) and its address (IPv6 by /64: one machine usually
    /// has a whole one); returns both counts within <paramref name="window"/>, 0 for what it doesn't name.
    /// </summary>
    public static (int Account, int Address) CountFailure(FailedSignInCounter failures, int? userId, string? from, DateTime time, TimeSpan window) =>
        (userId is { } id ? failures.Add($"account:{id.ToString(CultureInfo.InvariantCulture)}", time, window) : 0,
         from is null ? 0 : failures.Add($"ip:{from}", time, window));

    private static void FailedSignIn(ScanContext scan, AuditEntry entry)
    {
        var window = FailureWindow(scan.Settings);
        var threshold = Math.Clamp(scan.Settings.FailedSignInCount, 2, 1000);
        var minutes = ((int)window.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        var ip = IpOf(entry.Detail);
        var from = AddressKey(ip);
        var (count, fromIp) = CountFailure(scan.Failures, entry.UserId, from, entry.Time, window);
        if (entry.UserId is { } userId && count >= threshold)
        {
            // One alert for one account guessed at from one place: the address's count still went on above.
            var admin = IsPrivileged(scan, userId);
            scan.FailureAlerts.Add(new SecurityAlert(SecurityEvent.FailedSignIns,
                $"{Count(count)} failed sign-ins for {(admin ? "admin " : string.Empty)}{Name(entry.Username)}",
                $"{Count(count)} failed sign-ins for {Name(entry.Username)} in the last {minutes} minutes, the latest from {AddressWords(ip)}.",
                entry.Time, $"failed-signins:account:{userId.ToString(CultureInfo.InvariantCulture)}", entry.Username, ip)
            {
                Privileged = admin,
                Subjects = [Name(entry.Username)],
            });
            return;
        }

        if (from is not null && fromIp >= threshold)
        {
            scan.FailureAlerts.Add(new SecurityAlert(SecurityEvent.FailedSignIns, $"{Count(fromIp)} failed sign-ins from {from}",
                $"{Count(fromIp)} failed sign-ins from {AddressWords(from)} in the last {minutes} minutes, for one or more accounts.",
                entry.Time, $"failed-signins:ip:{from}", Address: ip) { Subjects = [from] });
        }
    }

    /// <summary>
    /// An account or an address locked out. An address's lockout names no account (<see cref="LockedAddress"/>), so it is
    /// reported and throttled by the address, not pinned on whichever account was tried last.
    /// </summary>
    private static void Lockout(ScanContext scan, AuditEntry entry)
    {
        var ip = IpOf(entry.Detail);
        var address = AddressKey(ip);
        var account = entry.Detail?.Contains(LockedAddress, StringComparison.Ordinal) == true ? null : entry.UserId;
        if (account is null)
        {
            scan.FailureAlerts.Add(new SecurityAlert(SecurityEvent.FailedSignIns, $"Sign-in locked for {AddressWords(ip)}",
                $"Too many failed sign-ins locked out {AddressWords(ip)}, for one or more accounts. It unlocks by itself after the lockout time.",
                entry.Time, $"lockout:{address ?? "unknown"}", Address: ip) { Subjects = [address ?? "an unknown address"] });
            return;
        }

        var admin = IsPrivileged(scan, account);
        scan.FailureAlerts.Add(new SecurityAlert(SecurityEvent.FailedSignIns,
            admin ? $"Sign-in locked for admin {Name(entry.Username)}" : $"Sign-in locked for {Name(entry.Username)}",
            $"Too many failed sign-ins locked out {Name(entry.Username)} (latest from {AddressWords(ip)}). It unlocks by itself after the lockout time.",
            entry.Time, $"lockout:{account.Value.ToString(CultureInfo.InvariantCulture)}", entry.Username, ip)
        {
            Privileged = admin,
            Subjects = [Name(entry.Username)],
        });
    }

    // An Admin or Co-Admin as the entries so far (and, before them, the last look) left the group.
    private static bool IsPrivileged(ScanContext scan, int? userId) => userId is { } id && scan.State.Admins.ContainsKey(id);

    /// <summary>A scan with this many failing accounts or addresses raises one alert for all of them.</summary>
    public const int AggregateFrom = 4;

    /// <summary>
    /// Raises the failed sign-in and lockout alerts one scan collected (each key's latest). Those about Admins and
    /// Co-Admins always go on their own. The rest do too when there are a few, or become one alert naming how many and
    /// the first few (Admins and Co-Admins first) when there are <see cref="AggregateFrom"/> or more, so a flood from many
    /// addresses can't crowd out everything else, and decoys can't hide an attack on an admin. When every one is about an
    /// Admin or Co-Admin there's nothing left to merge.
    /// </summary>
    public static void RaiseFailures(List<SecurityAlert> found, DateTime now, Action<SecurityAlert> raise)
    {
        // A key's latest alert, unless an earlier one was about an Admin or Co-Admin (demoted later in the same look):
        // that one stays, so it still goes on its own and urgently.
        var latest = found.GroupBy(a => a.ThrottleKey).Select(g => g.LastOrDefault(a => a.Privileged) ?? g.Last()).OrderByDescending(a => a.Privileged).ToList();
        if (latest.Count < AggregateFrom || latest.TrueForAll(a => a.Privileged))
        {
            latest.ForEach(raise);
            return;
        }

        latest.Where(a => a.Privileged).ToList().ForEach(raise);
        var who = latest.SelectMany(a => a.Subjects).Distinct().ToList();
        var named = string.Join(", ", who.Take(5)) + (who.Count > 5 ? $" and {Count(who.Count - 5)} more" : string.Empty);
        raise(new SecurityAlert(SecurityEvent.FailedSignIns, $"Failed sign-ins for {Count(who.Count)} accounts or addresses",
            $"{Count(who.Count)} accounts or addresses went over the failed sign-in limit or were locked out: {named}. The audit log has each failure.",
            now, SecurityAlertThrottle.ManyFailuresKey) { Count = latest.Count, Subjects = who });
    }

    /// <summary>
    /// One alert for the new email addresses (<see cref="AdminEmailChanges"/>) the same person, or HomePort itself, saved
    /// since the last look, naming the accounts and never an address. A sync that goes on for longer shares a key, so the
    /// rest of it follows in one summary.
    /// </summary>
    public static void RaiseEmailChanges(List<AuditEntry> found, Action<SecurityAlert> raise)
    {
        foreach (var group in found.GroupBy(entry => (entry.UserId, entry.Username, entry.Via)))
        {
            var last = group.Last();
            var accounts = group.Select(entry => DescribedAccount(entry.Detail)).GroupBy(account => account?.Id)
                .Select(same => (Name: Name(same.Last()?.Name), IsGone: same.Last()?.After == ": " + AdminEmailChanges.Removed)).ToList();
            var names = accounts.ConvertAll(account => account.Name);
            var gone = accounts.Where(account => account.IsGone).Select(account => account.Name).ToList();
            var who = List(names);
            var (bySync, one) = (last.Username is null, names.Count == 1);
            var now = gone.Count == 0 ? $"Their alerts and account emails go to the new {(one ? "one" : "ones")} now."
                : gone.Count == names.Count ? $"{(one ? "The account has" : "These accounts have")} no email address any more, so alerts and account emails only reach other addresses {(one ? "it has" : "they have")}."
                : $"Their alerts and account emails go to the new ones now, but {List(gone)} {(gone.Count == 1 ? "has" : "have")} no email address any more.";
            raise(new SecurityAlert(SecurityEvent.ProtectionOff,
                one ? gone.Count == 1 ? $"Email address removed for admin {who}" : $"New email address for admin {who}"
                    : gone.Count == 0 ? $"New email addresses for {Count(names.Count)} admins" : $"Email addresses changed for {Count(names.Count)} admins",
                $"{(bySync ? "A sync" : By(last))} {(gone.Count == names.Count ? "removed" : "changed")} the email address of {who}. {now} " +
                "If this wasn't planned, check Admin > Users and the audit log.",
                last.Time, bySync ? "admin-email:sync" : "admin-email:" + last.Id.ToString(CultureInfo.InvariantCulture), last.Username)
            { Always = true, Count = names.Count, Subjects = names, NameAgain = true });
        }

        static string List(List<string> names) => string.Join(", ", names.Take(20)) + (names.Count > 20 ? $" and {Count(names.Count - 20)} more" : string.Empty);
    }

    /// <summary>
    /// An entry too old to alert on (the watcher catching up after a long stop) still moves what the state remembers:
    /// the admins and the gate follow it, quietly, so a later entry is judged by the role it really had then.
    /// </summary>
    public static async Task ReplayAsync(ScanContext scan, AuditEntry entry, CancellationToken cancellationToken)
    {
        switch (entry.Action)
        {
            case "user.create" or "user.update" or "invite.redeem" or "user.delete" or Auth.LocalAccount.DeletedAction:
                await AdminChangeAsync(scan, entry, notify: false, cancellationToken);
                break;
            case "gate.proxy":
                GateChange(scan, entry, notify: false);
                break;
        }
    }

    /// <summary>An IPv4 address as it is, an IPv6 address as its /64; null for none.</summary>
    internal static string? AddressKey(string? ip) =>
        ip is null ? null
        : IPAddress.TryParse(ip, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !address.IsIPv4MappedToIPv6
            ? NewDevices.Network(ip)
            : ip;

    private static async Task NewDeviceAsync(ScanContext scan, AuditEntry entry, int userId, CancellationToken cancellationToken)
    {
        var user = await scan.Db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Username, u.GroupId }).FirstOrDefaultAsync(cancellationToken);
        if (user?.GroupId != GroupLevels.Admin ||
            await NewDevices.CheckAsync(scan.Db, userId, entry.SessionId, cancellationToken) is not { } device)
        {
            return;
        }

        scan.Raise(new SecurityAlert(SecurityEvent.NewDevice, $"New sign-in for admin {Name(user.Username)}",
            $"{Name(user.Username)} signed in with a browser and network HomePort hasn't seen for them before: {device.Key}" +
            $"{(device.Address is null ? string.Empty : $" ({device.Address})")}. If that wasn't them, end the session on the Users page and change their password.",
            entry.Time, $"new-device:{userId.ToString(CultureInfo.InvariantCulture)}", user.Username, device.Address)
        { Subjects = [device.Key], NameAgain = true });
    }

    /// <summary>
    /// Two-factor sign-in turned off for someone who was an Admin when it happened. Their name is the one the entry
    /// gives, else the one last seen for them as an admin (an account deleted since keeps it), else the current one.
    /// </summary>
    private static async Task TwoFactorOffAsync(ScanContext scan, AuditEntry entry, int? userId, CancellationToken cancellationToken)
    {
        if (userId is not { } id || !scan.State.Admins.TryGetValue(id, out var group) || group != GroupLevels.Admin || scan.State.ToldResets.Contains(entry.Id))
        {
            return;
        }

        var name = entry.UserId == id ? entry.Username
            : DescribedAccount(entry.Detail) is { } described && described.Id == id ? described.Name
            : scan.State.AdminNames.GetValueOrDefault(id)
              ?? await scan.Db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Username).FirstOrDefaultAsync(cancellationToken);
        var by = entry.UserId == id ? "They turned it off themselves" : $"{(entry.Username is null ? "Someone" : Name(entry.Username))} turned it off";
        scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, $"Two-factor sign-in turned off for admin {Name(name)}",
            $"{by}. {Name(name)} now signs in with a password alone until they set it up again.",
            entry.Time, $"protection-off:2fa:{id.ToString(CultureInfo.InvariantCulture)}", name)
        { Subjects = [Name(name)], By = entry.Username is null ? string.Empty : Name(entry.Username) });
    }

    private static bool IsByToken(AuditEntry entry) => entry.Via?.StartsWith("api:", StringComparison.Ordinal) == true;

    /// <summary>
    /// A token changed sign-in settings. One that changes another field than before, or makes one weaker than what alerted last, goes out
    /// at once and says what it was, as does one that leaves something else deciding who signs in than at the last alert; the summary names the rest. When every field of it is known to be harmless
    /// (<see cref="Settings.TokenField.Harmless"/>), it has a key of its own for the token and waits for that one's summary.
    /// </summary>
    private static async Task SignInByTokenAsync(ScanContext scan, AuditEntry entry, CancellationToken cancellationToken)
    {
        // "API token 5 'name': area field, area field": HomePort's own words after the last quote. The name before it is typed.
        var start = entry.Detail?.LastIndexOf("': ", StringComparison.Ordinal) ?? -1;
        var changed = start < 0 ? string.Empty : entry.Detail![(start + 3)..];
        var inUse = Settings.WeakerField.TakeInUse(ref changed);
        var fields = changed.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(Settings.WeakerField.Read).ToArray();
        if (Array.Exists(fields, field => field.SameEffect))
        {
            fields = Array.FindAll(fields, field => !field.SameEffect);
            if (fields.Length == 0)
            {
                return;
            }
        }

        // What the same save wrote about single sign-on: it's all in one transaction, and this entry is its last.
        var before = await scan.Db.AuditLog.AsNoTracking().Where(a => a.Id < entry.Id && a.Via == entry.Via && a.Action == Auth.SignInChanges.ByTokenAction)
            .MaxAsync(a => (long?)a.Id, cancellationToken) ?? 0;
        var also = await scan.Db.AuditLog.AsNoTracking().Where(a => a.Id > before && a.Id < entry.Id && a.Via == entry.Via &&
                (a.Action == Auth.Oidc.OidcAdminActions.ProviderAction || a.Action == Auth.Oidc.OidcAdminActions.LinkAdminsAction || a.Action == Auth.Oidc.OidcAdminActions.AdminGroupsAction))
            .OrderBy(a => a.Id).Select(a => new { a.Action, a.Detail }).ToListAsync(cancellationToken);

        var harmless = fields.Length > 0 && Array.TrueForAll(fields, field => Settings.TokenFields.IsHarmless(field.Name[(field.Name.LastIndexOf(' ') + 1)..])) &&
            also.TrueForAll(a => a.Action == Auth.Oidc.OidcAdminActions.ProviderAction);
        var what = fields.Length > 0 ? string.Join(", ", fields.Select(field => field.Words)) : "the sign-in settings";
        var details = harmless ? string.Empty : string.Concat(also.Select(a => $" {a.Detail}."));
        scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, harmless ? "An API token changed sign-in settings" : "An API token changed how people sign in",
            $"API token {entry.Via?.Split(':')[^1]} of {Name(entry.Username)} changed {what}.{details}" +
            (also.Count > 0 && !harmless ? " Whoever controls a single sign-on provider can sign in as the people linked to it." : string.Empty) +
            " If this wasn't planned, revoke the token on the API tokens page and check Admin > Sign-in and Admin > Single sign-on.",
            entry.Time, (harmless ? "signin-by-token:" : "signin-by-token:change:") + entry.Via, entry.Username)
        {
            Always = true,
            Subjects = [.. fields.Select(field => field.Name)],
            NameAgain = true,
            // One key per token, so a loop is one alert and a summary.
            Kinds = harmless ? [] : [.. fields.Select(field => field.Name)],
            Weakened = [.. fields.Where(field => field.Weaker)],
            Numbers = [.. fields.Where(field => field.Level is not null)],
            WhoSignsIn = [.. fields.Where(field => field.Now is not null && Settings.TokenFields.PartOf(field.Name) is not null)],
            InUse = inUse,
            By = ByToken(entry),
        });
    }

    private static void ApiKey(ScanContext scan, AuditEntry entry) =>
        scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "API key replaced",
            $"{By(entry)} replaced HomePort's API key. Apps still using the old key stop working; anyone holding the new one acts as an Admin.",
            entry.Time, "protection-off:apikey", entry.Username));

    /// <summary>
    /// An app made public (<see cref="Gate.Proxy.GateAdmin.PublicAction"/>: switched to, or made with, no sign-in or sign-in only on
    /// some paths), whatever made the change: the gate page, the tab editor, the admin API, an import or an approved plan.
    /// Each one alerts on its own.
    /// </summary>
    private static SecurityAlert AppMadePublic(AuditEntry entry)
    {
        var app = PublicAddress(entry.Detail) ?? "an app";
        return new SecurityAlert(SecurityEvent.AppPublic, $"An app was made public: {app}",
            $"{By(entry)} made {app} public: HomePort no longer asks people to sign in before they reach it ({Gate.Proxy.GateSummary.ModeLabel(GateMode.Open)}, or " +
            "sign-in only on some paths). Anyone who finds the address, from anywhere on the internet, can open it and try the app's own " +
            "sign-in. If this wasn't planned, switch it back on Admin > Gate or in its tab's editor.",
            entry.Time, "app-public:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username);
    }

    /// <summary>
    /// The app's address in a <see cref="Gate.Proxy.GateAdmin.PublicAction"/> entry ("Gated app 3 'tv.example.com': …"),
    /// only when it reads as a host name with an optional path, as the gate saves them; null otherwise.
    /// </summary>
    internal static string? PublicAddress(string? detail) =>
        detail is not null && PublicApp().Match(detail) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>
    /// Paths of an app made public without the whole app becoming so (<see cref="Gate.Proxy.GateAdmin.PublicPathsAction"/>:
    /// a public path rule, or a sign-in rule or path dropped), from any of the routes <see cref="AppMadePublic"/> lists.
    /// One alert per save, however many paths it opened: up to three by name, when each reads as a plain path and doesn't
    /// look like a secret, then how many more. Also when it can't be told whether they opened
    /// (<see cref="Gate.Proxy.GateAdmin.MaybePublicPathsAction"/>), and then it says that.
    /// </summary>
    private static SecurityAlert PathsMadePublic(AuditEntry entry)
    {
        var app = PublicAddress(entry.Detail) ?? "an app";
        var read = Gate.Proxy.GateAdmin.ReadPaths(entry.Detail);
        // An entry it can't read still says how many at its start, and there may be more in it: never less than it says.
        var (count, named) = read is { } whole ? Listed(whole.First)
            : (PathCount().Match(entry.Detail ?? string.Empty) is { Success: true } start ? int.Parse(start.Groups[1].Value, CultureInfo.InvariantCulture) : 1, null);
        var unread = read is null ? "HomePort couldn't read all of its audit log entry, so there may be more: look it up on Admin > Audit log. " : null;
        var one = count <= 1;
        const string unsure = "Some of the app's rules differ only in capitals, or have letters whose capitals HomePort can't compare";
        if (entry.Action == Gate.Proxy.GateAdmin.MaybePublicPathsAction)
        {
            return new SecurityAlert(SecurityEvent.AppPublic, $"{(one ? "A path" : "Paths")} on {app} may now open without signing in{(named is null ? null : ": " + named)}",
                $"{By(entry)} changed the rules for {named ?? Counted(count)} on {app}. {unsure}, " +
                $"so it can't tell whether anyone can now reach something there without signing in. {unread}Check the app's path rules on " +
                "Admin > Gate. Writing each path the same way everywhere, in plain letters where you can, avoids this.",
                entry.Time, "app-public:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username);
        }

        var title = one ? $"A path on {app} was made public" : $"Paths on {app} were made public";
        var also = read?.Maybe is { } maybe ? Listed(maybe) : default;
        return new SecurityAlert(SecurityEvent.AppPublic, (named is null ? title : $"{title}: {named}") + (also.Count > 0 || unread is not null ? "; more may be open now" : null),
            $"{By(entry)} made {named ?? Counted(count)} on {app} public: HomePort " +
            $"no longer asks people to sign in before they reach {(one ? "it" : "them")}. Anyone who finds the address, from anywhere on the internet, " +
            $"can open {(one ? "it" : "them")}. " +
            (also.Count > 0 ? $"This may be open now too: {also.Named ?? Counted(also.Count)}. {unsure}, so it can't tell. " : null) + unread +
            "If this wasn't planned, change the app's path rules on Admin > Gate.",
            entry.Time, "app-public:" + entry.Id.ToString(CultureInfo.InvariantCulture), entry.Username);

        static string Counted(int count) => count <= 1 ? "a path" : string.Create(CultureInfo.InvariantCulture, $"{count} paths");

        // How many, and the ones that can be named: none when one of them doesn't read as a plain path.
        static (int Count, string? Named) Listed(Gate.Proxy.GateListed listed)
        {
            List<string> paths = listed.Paths.All(path => PlainPath().IsMatch(path)) ? [.. listed.Paths.Where(path => !AuditRedaction.LooksSecret(path))] : [];
            var rest = listed.Count - paths.Count;
            return (listed.Count, paths.Count == 0 ? null : string.Join(", ", paths) + (rest > 0 ? string.Create(CultureInfo.InvariantCulture, $" and {rest} more") : string.Empty));
        }
    }

    /// <summary>
    /// An account created in, moved into or out of, or deleted from the Admin or Co-Admin group, as the entry says, in
    /// the order it happened, so promoting someone and demoting (or deleting) them again before the next look still
    /// alerts. What <see cref="ScanContext.State"/> remembers follows, and the watcher's snapshot of the group stays the
    /// fallback for changes no entry describes. Without <paramref name="notify"/> (<see cref="ReplayAsync"/>) only the state follows.
    /// Returns whether it raised the alert about a new Admin.
    /// </summary>
    private static async Task<bool> AdminChangeAsync(ScanContext scan, AuditEntry entry, bool notify, CancellationToken cancellationToken)
    {
        if (DescribedAccount(entry.Detail) is not { } account)
        {
            return false;
        }

        var (id, name, rest) = account;
        // They were in the group all along, but blocked: whoever gets that account now is as good as a new Admin.
        var back = entry.Action == "user.update" && rest.StartsWith(": enabled, from SHIP; ", StringComparison.Ordinal);

        // Only HomePort's own text after the name is read, so a name like "bob group 4 to 0" changes nothing.
        int? group = entry.Action switch
        {
            "user.delete" or Auth.LocalAccount.DeletedAction => int.MaxValue,
            "user.update" when GroupChange().Match(rest) is { Success: true } change => Level(change.Groups[2].Value),
            "user.update" when back && CreatedIn().Match(rest) is { Success: true } again => Level(again.Groups[1].Value),
            "user.create" when rest.StartsWith(": Admin", StringComparison.Ordinal) => GroupLevels.Admin,
            "user.create" or "invite.redeem" when CreatedIn().Match(rest) is { Success: true } created => Level(created.Groups[1].Value),
            _ => null,
        };
        if (group is not { } to)
        {
            return false;
        }

        var admins = scan.State.Admins;
        if (to > GroupLevels.CoAdmin)
        {
            scan.StateChanged |= admins.Remove(id) | scan.State.AdminNames.Remove(id);
            return false;
        }

        var isNew = notify && (back || !admins.TryGetValue(id, out var before) || before > to);
        if (isNew)
        {
            scan.Raise((await NewAdminAsync(scan.Db, id, name, to, entry.UserId == id ? null : entry.Username is null ? "HomePort" : Name(entry.Username), entry.Time, entry.Id, cancellationToken)).Alert);
        }

        if (!admins.TryGetValue(id, out var known) || known != to || scan.State.AdminNames.GetValueOrDefault(id) != name)
        {
            admins[id] = to;
            scan.State.AdminNames[id] = name;
            scan.StateChanged = true;
        }

        return isNew;
    }

    /// <summary>The password of an Admin or Co-Admin set by somebody else, a script or an emailed link (<see cref="AdminHistory.IsPasswordReset"/>).</summary>
    private static void PasswordReset(ScanContext scan, AuditEntry entry)
    {
        if (DescribedAccount(entry.Detail) is not { } account || !AdminHistory.IsPasswordReset(entry.Action, entry.UserId, entry.Detail!, account.Id) ||
            scan.State.ToldResets.Contains(entry.Id))
        {
            return;
        }

        var import = AdminHistory.IsImport(entry.Action, entry.Detail!);
        var how = entry.Action == SelfService.PasswordRecovery.ResetAction ? "through an emailed link"
            : import ? "by an import from Organizr"
            : entry.Via?.Split(':') is ["api" or "mcp", var token] ? $"by a script (API token {token} of {Name(entry.Username)})"
            : entry.UserId is not { } by ? entry.Username == Admin.AdminCommands.Caller.Username ? "on the server's command line"
                : entry.Username == Compat.CompatCaller.ApiKeyUsername ? "by a script (HomePort's API key)" : "by someone"
            : $"by {(scan.State.Admins.TryGetValue(by, out var level) ? level == GroupLevels.Admin ? "the Admin " : "the Co-Admin " : string.Empty)}{Name(entry.Username)}";
        var set = import ? "set again" : "reset";
        // Another way, or somebody else, is news. The same again waits for the summary.
        var way = entry.Action == SelfService.PasswordRecovery.ResetAction ? "link" : import ? "import" : "set";
        scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, $"Password {set} for admin {Name(account.Name)}",
            $"The password of {Name(account.Name)} was {set} {how} on {entry.Time.ToString("d MMMM yyyy, HH:mm", CultureInfo.InvariantCulture)} (UTC). " +
            "If nobody expected that, give the account a new password and end its sessions on Admin > Users.",
            entry.Time, string.Create(CultureInfo.InvariantCulture, $"protection-off:password:{account.Id}:{way}:{entry.UserId}:{(entry.UserId is null ? entry.Username : null)}:{entry.Via}"), account.Name)
        { How = how, Subjects = [Name(account.Name)], By = string.Empty });
    }

    /// <summary>The built-in gate switched by an admin, in order: off after on alerts, even when it's back on by the next look.</summary>
    private static void GateChange(ScanContext scan, AuditEntry entry, bool notify)
    {
        bool? on = entry.Detail?.StartsWith("Built-in gate on", StringComparison.Ordinal) == true ? true
            : entry.Detail?.StartsWith("Built-in gate off", StringComparison.Ordinal) == true ? false
            : null;
        if (on is not { } now || scan.State.GateOn == now)
        {
            return;
        }

        if (notify && scan.State.GateOn == true && !now)
        {
            scan.Raise(GateOff(entry, entry.Time));
        }

        scan.State.GateOn = now;
        scan.StateChanged = true;
    }

    /// <summary>An account that is now an Admin or Co-Admin; <paramref name="by"/> who did it, when known.</summary>
    /// <param name="entry">The audit entry that says so, if one does: what happened after it has alerts of its own.</param>
    /// <returns>The alert, and the entries of the resets it names.</returns>
    public static async Task<(SecurityAlert Alert, IReadOnlyList<long> Resets)> NewAdminAsync(
        HomePortDb db, int id, string? username, int group, string? by, DateTime time, long? entry, CancellationToken cancellationToken)
    {
        var role = group == GroupLevels.Admin ? "an Admin" : "a Co-Admin";
        var name = Name(username);
        var who = by is null ? string.Empty : $" {by} made the change.";
        // With any of it, the alert is never switched off, and only held back when it has nothing new to say.
        var before = await AdminHistory.ReadAsync(db, id, username, time, entry, cancellationToken);
        var key = $"new-admin:{id.ToString(CultureInfo.InvariantCulture)}";
        return (new SecurityAlert(SecurityEvent.NewAdmin, $"{name} is now {role}",
            $"The account {name} is now {role}.{who}{before.Text} If you didn't expect this, check the Users page and the audit log.",
            time, before.Text.Length == 0 ? key : string.Create(CultureInfo.InvariantCulture, $"{key}:{group}:{before.Key}"), username)
        { Always = before.Text.Length > 0, Subjects = [$"{name} as {role}"], NameAgain = true, By = by ?? string.Empty }, before.Resets);
    }

    private static int? Level(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var level) ? level : null;

    /// <summary>The built-in gate went from on to off (the watcher compares the stored setting, whatever changed it).</summary>
    public static SecurityAlert GateOff(AuditEntry? entry, DateTime time) =>
        new(SecurityEvent.ProtectionOff, "Built-in gate switched off",
            $"{(entry is null ? "Someone" : By(entry))} switched the built-in gate off. The apps it protected are no longer behind HomePort's sign-in.",
            time, "protection-off:gate", entry?.Username);

    /// <summary>
    /// A directory or app sign-on section saved with weaker TLS (<see cref="TlsChanges"/>), in order, so weakening it and
    /// putting it back before the next look still alerts.
    /// </summary>
    private static void TlsChange(ScanContext scan, AuditEntry entry)
    {
        if (TlsChanges.SectionIn(entry.Detail) is not { } section)
        {
            return;
        }

        scan.Raise(TlsWeakened(TlsChanges.Label(section), entry.Time, section, entry));
        scan.TlsAlerted.Add(section);
    }

    /// <summary>
    /// The TLS weakening of a settings section: from its audit entry (<paramref name="entry"/>, naming who saved it), or
    /// found by comparing what was stored before and after.
    /// </summary>
    public static SecurityAlert TlsWeakened(string label, DateTime time, string section, AuditEntry? entry = null) =>
        new(SecurityEvent.ProtectionOff, $"{label}: TLS check weakened",
            entry is null
                ? $"The {label} settings were saved with TLS or its certificate check turned off or loosened. The audit log shows who changed settings around then."
                : $"{By(entry)} saved the {label} settings with TLS or its certificate check turned off or loosened.",
            time, $"protection-off:tls:{section}", entry?.Username);

    /// <summary>An account name for an alert, with anything that looks like a secret masked.</summary>
    public static string Name(string? username) =>
        AuditRedaction.Redact(username) is { Length: > 0 } name ? (name.Length > 100 ? name[..100] : name) : "an unknown account";

    // As the alerts about it say: the number, never the name somebody gave it.
    private static string? ByToken(AuditEntry entry) => IsByToken(entry) ? $"API token {entry.Via!.Split(':')[^1]} of {Name(entry.Username)}" : null;

    /// <summary>Who changed it: a person, a token by itself, or the Admin who approved a token's plan. The token is named.</summary>
    private static async Task<string> WhoAsync(ScanContext scan, AuditEntry entry, CancellationToken cancellationToken)
    {
        var (kind, id) = entry.Via?.Split(':') is [var before, var after] ? (before, after) : (null, null);
        var planned = kind == Admin.AdminVia.Plan;
        var tokenId = planned ? await scan.Db.AgentPlans.AsNoTracking().Where(p => p.Id == id).Select(p => p.CreatedByTokenId).FirstOrDefaultAsync(cancellationToken)
            : int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        var name = tokenId is null ? null : await scan.Db.ApiTokens.AsNoTracking().Where(t => t.Id == tokenId).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken);
        var token = tokenId is null ? null : string.Create(CultureInfo.InvariantCulture, $"API token {tokenId}") + (name is null ? string.Empty : $" (\"{Name(name)}\")");
        return planned ? $"{By(entry)} approved a plan{(token is null ? string.Empty : $" of {token}")}, which"
            : token is null ? By(entry) : $"{token} of {By(entry)}";
    }

    private static string By(AuditEntry entry) => entry.Username is null ? "Someone" : Name(entry.Username);

    private static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);

    private static string AddressWords(string? ip) =>
        ip is null ? "an unknown address" : IPAddress.TryParse(ip, out var address) && IPAddress.IsLoopback(address) ? "this computer" : ip;

    /// <summary>The <c>ip=</c> part of a sign-in entry, when it's an address.</summary>
    internal static string? IpOf(string? detail) =>
        detail is not null && Ip().Match(detail) is { Success: true } match && IPAddress.TryParse(match.Groups[1].Value, out var address)
            ? address.ToString()
            : null;

    // "User 5 'bob' through the API" (AdminAudit.Describe).
    private static int? UserIdIn(string? detail) =>
        detail is not null && DescribedUser().Match(detail) is { Success: true } match &&
        int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    // "two-factor sign-in turned off for user 5" (TwoFactorReset).
    private static int? ResetUserId(string? detail) =>
        detail is not null && ResetUser().Match(detail) is { Success: true } match &&
        int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    // "Config keys: a, b" (ConfigUpdate).
    private static string[] ConfigKeys(string? detail) =>
        detail?.StartsWith("Config keys: ", StringComparison.Ordinal) == true
            ? detail["Config keys: ".Length..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];

    [GeneratedRegex(@"\bip=(\S+)")]
    private static partial Regex Ip();

    [GeneratedRegex(@"^User ([0-9]+) '")]
    private static partial Regex DescribedUser();

    [GeneratedRegex(@"^Gated app [0-9]+ '([a-z0-9.-]{1,253}(?:/[a-z0-9-]{1,40}){0,2})'")]
    private static partial Regex PublicApp();

    [GeneratedRegex(@"^Gated app [0-9]+ '[^']*': ([0-9]{1,6}) paths? ")]
    private static partial Regex PathCount();

    // The root, or up to ten parts of plain letters.
    [GeneratedRegex(@"\A(?:/|(?:/[A-Za-z0-9._~-]{1,60}){1,10})\z")]
    private static partial Regex PlainPath();

    /// <summary>
    /// "User 5 'bob': group 4 to 0", "User 5 'bob': username; in group 1", "User 5 'bob': Admin" (the command line),
    /// "User 5 'bob' created with invite 3 (1 of 5 used); in group 4; ip=…" (AdminAudit.Describe and InGroup,
    /// InviteRules): the id, the name and HomePort's text after it. A name may hold quotes and anything else; the text
    /// after it never holds a quote, so the name ends at the last one.
    /// </summary>
    internal static (int Id, string Name, string After)? DescribedAccount(string? detail)
    {
        if (detail is null || AccountHead().Match(detail) is not { Success: true } head ||
            !int.TryParse(head.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        var end = detail.LastIndexOf('\'');
        return end < head.Length ? null : (id, detail[head.Length..end], detail[(end + 1)..]);
    }

    [GeneratedRegex(@"^User ([0-9]+) '")]
    private static partial Regex AccountHead();

    // In the field list after the name: ": email, group 4 to 0, locked".
    [GeneratedRegex(@"^: (?:.*, )?group ([0-9]+) to ([0-9]+)(?:,|$)")]
    private static partial Regex GroupChange();

    // At the very end of a new account's text: "; in group 4", or "; in group 4; ip=…" after an invite.
    [GeneratedRegex(@"; in group ([0-9]+)(?:; ip=[^\s;]*)?$")]
    private static partial Regex CreatedIn();

    [GeneratedRegex(@"\bfor user ([0-9]+)$")]
    private static partial Regex ResetUser();
}
