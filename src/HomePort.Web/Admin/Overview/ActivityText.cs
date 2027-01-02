using System.Globalization;
using HomePort.Web.Admin.Audit;

namespace HomePort.Web.Admin.Overview;

/// <summary>
/// An audit entry as a short sentence for the Overview ("bob added a tab"). Known actions have their own words; any
/// other <c>area.verb</c> falls back to the verb and area, and anything else to the action key itself.
/// </summary>
internal static partial class ActivityText
{
    private static readonly Dictionary<string, string> Phrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["signin.ok"] = "signed in",
        ["signin.oidc"] = "signed in with single sign-on",
        ["signin.recovery-code"] = "signed in with a recovery code",
        ["signin.failed"] = "failed to sign in",
        [Auth.LocalAccount.UsedAction] = "signed in with the Local account",
        [Auth.LocalAccount.WrongCodeAction] = "typed the right password but a wrong code",
        [Auth.LocalAccount.DeletedAction] = "deleted the Local account",
        [Auth.LocalAccount.RenewedAction] = "set up the Local account again",
        [Auth.LocalAccount.PasswordAction] = "changed the Local account's password",
        ["signin.blocked"] = "was locked out after failed sign-ins",
        ["signin.background"] = "changed the sign-in background",
        ["signin.directory-refused"] = "was refused by the directory",
        ["signin.stale-password-refused"] = "tried an old directory password",
        ["session.revoke"] = "ended a session",
        [HomePort.Data.ProviderConnection.EndedAction] = "ended sessions from when the clock was ahead",
        ["session.revoke-others"] = "signed out their other sessions",
        ["user.password-reset"] = "reset a password",
        [HomePort.Data.AdminEmailChanges.Action] = "changed an Admin's or Co-Admin's email address",
        ["user.2fa.on"] = "turned on two-factor sign-in",
        ["user.2fa.off"] = "turned off two-factor sign-in",
        [Auth.RecoveryCodes.RenewedAction] = "made new recovery codes",
        ["user.2fa.reset"] = "reset someone's two-factor sign-in",
        ["user.signout-all"] = "signed someone out everywhere",
        ["user.session.revoke"] = "ended someone's session",
        ["user.sso-link"] = "linked a single sign-on account",
        ["oidc.link"] = "linked a single sign-on account",
        ["oidc.link-admins"] = "let single sign-on link admin accounts",
        ["oidc.provider"] = "changed a single sign-on provider",
        ["oidc.global"] = "changed who may sign in with single sign-on",
        ["oidc.ship-read-failed"] = "couldn't read people and groups from SHIP",
        ["oidc.ship-read-works"] = "could read people and groups from SHIP again",
        ["oidc.ship-on"] = "turned on users and groups from SHIP",
        ["oidc.ship-off"] = "turned off users and groups from SHIP",
        ["oidc.ship-held"] = "is waiting: many people would lose access because of SHIP",
        ["oidc.ship-match"] = "is waiting: does an account belong to the same person in SHIP?",
        ["oidc.ship-approved"] = "approved changes from SHIP",
        ["oidc.ship-frozen"] = "found a group missing from SHIP's answer",
        ["oidc.ship-levels"] = "changed which SHIP groups give a level",
        ["oidc.admin-groups"] = "let single sign-on make Admins or Co-Admins",
        ["oidc.link-start"] = "confirmed linking a single sign-on account to an admin",
        ["oidc.connect-start"] = "started connecting SHIP",
        ["oidc.connect-return"] = "came back from SHIP's approval page",
        ["oidc.connect-other-ship"] = "got an answer from another SHIP, and refused it",
        ["oidc.connect-done"] = "connected SHIP",
        ["oidc.connect-refused"] = "couldn't connect SHIP",
        ["oidc.connect-other-issuer"] = "found another SHIP's sign-in details, and didn't set up sign-in",
        ["oidc.connect-reused"] = "was told by SHIP that an approval was used twice",
        ["oidc.connect-secret-refused"] = "was told by SHIP that the secret from connecting doesn't work any more",
        ["oidc.connect-mismatch"] = "got an answer from SHIP that didn't match",
        ["oidc.connect-expired"] = "was too late with SHIP's approval",
        ["stepup.update"] = "changed how sensitive actions are confirmed",
        ["stepup.weaken"] = "loosened how sensitive actions are confirmed",
        ["settings.repair"] = "saved settings again that couldn't be read",
        ["stepup.confirm"] = "confirmed it was them with single sign-on",
        ["https.update"] = "changed HomePort's own https",
        ["https.reset"] = "turned HomePort's own https off",
        ["address.update"] = "changed HomePort's address and network settings",
        ["address.confirm"] = "confirmed the new address and network settings",
        ["address.undo"] = "undid a change to the address and network settings",
        ["address.reset"] = "went back to the Compose address and network settings",
        ["certificate.install"] = "added a certificate",
        ["certificate.renew"] = "renewed a certificate",
        ["certificate.expiring"] = "warned that a certificate expires soon",
        ["certificate.unusable"] = "found a certificate it can't use",
        ["certificate.chain"] = "changed a certificate's intermediates",
        ["certificate.request"] = "made a certificate signing request",
        ["certificate.request-cancel"] = "cancelled a certificate signing request",
        ["certificate.request-expired"] = "deleted a signing request that ran out",
        ["certificate.drop-previous"] = "deleted a previous certificate",
        ["certificate.remove"] = "removed a certificate",
        ["certificate.choices"] = "changed which certificate is used",
        ["config.update"] = "changed settings",
        ["config.apikey"] = "generated a new API key",
        ["config.tls-weakened"] = "saved weaker TLS settings",
        ["homepage.test"] = "tested a homepage app's connection",
        ["homepage.update"] = "changed the homepage",
        ["homepage.reorder"] = "reordered the homepage",
        ["homepage.customca"] = "changed the homepage's custom CA",
        ["gate.proxy"] = "switched the built-in gate",
        ["gate.settings"] = "changed the gate settings",
        ["gate.import"] = "imported gate rules",
        ["gate.app.create"] = "added a gated app",
        ["gate.app.update"] = "changed a gated app",
        ["gate.app.delete"] = "deleted a gated app",
        ["gate.app.public"] = "made a gated app public",
        ["gate.app.public-paths"] = "made paths of a gated app public",
        ["gate.app.maybe-public-paths"] = "changed paths of a gated app that may now be public",
        ["gate.app.lan-paths"] = "opened paths of a gated app on the LAN",
        ["gate.app.trust"] = "trusted an app with HomePort sessions",
        ["gate.addresses"] = "changed the app address settings",
        ["gate.wildcard"] = "tested the app domain wildcard",
        ["ldap.ca"] = "changed the directory's CA certificate",
        ["import.organizr"] = "imported from Organizr",
        ["audit.export"] = "exported the audit log",
        ["audit.prune"] = "cleared old audit entries",
        ["audit.retention"] = "changed how long the audit log is kept",
        ["speedtest.clear"] = "cleared the speed test results",
        ["system.restart"] = "restarted HomePort",
        ["setup.complete"] = "finished setting up HomePort",
        ["signin.selfservice.update"] = "changed Recovery & sign-up",
        ["apitoken.create"] = "made an API token",
        ["apitoken.extend"] = "extended an API token",
        ["apitoken.never-expires"] = "let an API token never expire",
        ["apitoken.revoke"] = "revoked an API token",
        ["logbook.source.register"] = "registered a Logbook source",
        ["logbook.source.approve"] = "approved a Logbook source",
        ["logbook.source.revoke"] = "revoked a Logbook source",
        ["logbook.source.disconnect"] = "disconnected itself from the Logbook",
        ["logbook.source.rotate"] = "replaced a Logbook source's key",
        ["logbook.settings"] = "changed the Logbook settings",
        ["logbook.prune"] = "deleted old Logbook entries",
        ["apitoken.clear"] = "cleared ended API tokens",
        ["database.backup"] = "made a backup",
        ["database.backup.delete"] = "deleted a backup",
        ["database.backup.download"] = "downloaded a backup",
        ["database.backup.prune"] = "removed old backups",
        ["database.backup.settings"] = "changed the backup settings",
        ["database.export"] = "exported the database",
        ["database.export.download"] = "downloaded a database export",
        ["database.restore.preview"] = "opened a backup archive",
        ["database.restore.rejected"] = "chose a backup that can't be restored",
        ["database.restore.rehearsal"] = "tried out a restore, without changing anything",
        ["database.restore.rehearsal.failed"] = "tried out a restore, which found problems",
        ["database.restore.staged"] = "got a restore ready for the next start",
        ["database.restore.cancel"] = "cancelled a restore",
        ["database.restore"] = "restored its database",
        ["database.restore.failed"] = "couldn't do a restore",
        ["alerts.settings"] = "changed the security alert settings",
        ["alerts.source-off"] = "switched off an app's alerts",
        ["alerts.test"] = "sent a test security alert",
        ["mail.update"] = "changed the email settings",
        ["mail.test"] = "sent a test email",
        ["tab.dots"] = "switched tabs' up/down dots",
        ["tab.framecheck"] = "checked whether a tab can be shown inside HomePort",
        ["credential.due"] = "found a credential due for renewal",
        ["mail.test.failed"] = "sent a test email that didn't arrive",
        ["homepage.pause"] = "paused downloads",
        ["homepage.resume"] = "resumed downloads",
        ["homepage.download"] = "sent a search result to download",
        ["homepage.unifi"] = "changed the UniFi widget",
        ["homepage.request.create"] = "requested media",
        ["homepage.request.approve"] = "approved a media request",
        ["homepage.request.deny"] = "declined a media request",
        ["homepage.request.delete"] = "deleted a media request",
        ["tab.image.upload"] = "uploaded a tab image",
        ["tab.image.delete"] = "deleted a tab image",
        ["tab.dock.check"] = "checked a docked app",
        ["tab.dock.manifest"] = "looked up whether an app can dock",
        ["tab.dock.start"] = "started connecting an app to HomePort",
        ["tab.dock.pair"] = "connected an app to HomePort",
        ["tab.dock.update"] = "updated what HomePort knows about a docked app",
        ["tab.dock.remove"] = "disconnected a docked app",
        ["api.reads"] = "read through the admin API",
        ["api.refused"] = "was refused by the admin API",
        ["apitoken.create-high"] = "made a HIGH-RISK API token (admin:high)",
        ["apitoken.extend-high"] = "extended a HIGH-RISK API token (admin:high)",
        ["apitoken.widened"] = "widened an API token's access",
        ["apitoken.refused"] = "used an API token that was refused",
        ["apitoken.trust-on"] = "let an API token apply its changes without approval",
        ["apitoken.trust-off"] = "required approval from an API token again",
        ["apitoken.trusted-apply"] = "changed something with an API token, without approval",
        ["plan.create"] = "made an agent plan",
        ["plan.apply"] = "approved and applied an agent plan",
        ["plan.reject"] = "rejected an agent plan",
        ["plan.cancel"] = "cancelled an agent plan",
        ["admin-cli.list-admins"] = "listed the admins on the command line",
        ["admin-cli.setup-token"] = "read the setup token on the command line",
        ["admin-cli.refused"] = "was refused a command on the command line",
        ["alerts.test.failed"] = "sent a test security alert that didn't arrive",
        ["alerts.delivery-failed"] = "couldn't deliver a security alert",
        ["chat.clear"] = "deleted all chat messages",
        ["chat.delete"] = "deleted a chat message",
        ["database.journal"] = "changed the database journal mode",
        ["healthchecks.run"] = "ran the health checks",
        ["shuckstop.run"] = "checked drive deals",
        ["shuckstop.run-failed"] = "couldn't check drive deals",
        ["shuckstop.email-error"] = "couldn't email drive deals",
        ["import.secret-delete"] = "deleted an unused imported secret",
        ["invite.redeem"] = "created an account with an invite",
        ["invite.redeem-rejected"] = "refused an invite code",
        ["invite.email-error"] = "couldn't email an invite",
        [Auth.SignInChanges.ByTokenAction] = "changed how people sign in, with an API token",
        ["ldap.groups"] = "changed the directory group mapping",
        ["ldap.groups-preview"] = "tested someone's directory groups",
        ["ldap.lastAdminKept"] = "stayed Admin as the last one, whatever the directory groups say",
        ["oidc.lastAdminKept"] = "stayed Admin as the last one, whatever single sign-on says",
        ["signin.2fa-unreadable"] = "couldn't use their two-factor codes: the stored secret can't be read",
        ["signin.2fa-malformed"] = "couldn't use their two-factor codes: the stored secret is damaged",
        ["signin.attributes"] = "changed where user attributes come from",
        ["signin.attributes-preview"] = "tested someone's user attributes",
        ["signin.directory-collision"] = "was refused: the directory name belongs to another account",
        ["signin.directory-denied"] = "was refused by the directory group mapping",
        ["signin.oidc-refused"] = "was refused at single sign-on",
        ["user.attributes"] = "got new account details",
        ["user.attributes-collision"] = "kept an old name or address: another account has the new one",
        ["user.attributes-refused"] = "kept their old email addresses: the new ones are too long",
        ["user.avatar.upload"] = "uploaded a profile picture",
        ["user.avatar.remove"] = "removed a profile picture",
        ["user.directory-link"] = "linked an account to the directory",
        ["user.directory-unlink"] = "made a directory account local",
        ["user.links-removed"] = "removed single sign-on links",
        ["user.plex.link"] = "linked a Plex account",
        ["user.plex.unlink"] = "unlinked a Plex account",
        ["user.register"] = "created their own account",
        ["user.screen-lock"] = "locked the screen",
        ["user.screen-unlock"] = "unlocked the screen",
    };

    // Areas whose key isn't a word people use.
    private static readonly Dictionary<string, string> Nouns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["apitoken"] = "API token",
    };

    /// <summary>
    /// "bob added a tab"; "HomePort cleared old audit entries" without a user; a failed sign-in without one is "Failed
    /// sign-in (unknown account)" (the name typed matched no account) and any other sign-in "Someone ...".
    /// </summary>
    public static string Describe(string action, string? username)
    {
        if (username is null && action.Equals("signin.failed", StringComparison.OrdinalIgnoreCase))
        {
            return "Failed sign-in (unknown account)";
        }

        var who = username ?? (action.StartsWith("signin.", StringComparison.OrdinalIgnoreCase) ? "Someone" : "HomePort");
        return $"{who} {Phrase(action)}";
    }

    /// <summary>
    /// <paramref name="total"/> entries of one kind (<see cref="Family"/>) by one person, about <paramref name="things"/>
    /// different things: "bob changed 8 homepage widgets", "bob changed a tab 3 times", "3 failed sign-ins (unknown
    /// account)", "bob reordered the tabs 2 times".
    /// </summary>
    public static string DescribeMany(string family, string? username, int total, int things)
    {
        if (family.Equals("signin.failed", StringComparison.OrdinalIgnoreCase))
        {
            var failures = HumanText.Count(total, "failed sign-in");
            return username is null ? $"{failures} (unknown account)" : $"{failures} for {username}";
        }

        if (Counted(family) is { } counted)
        {
            var who = username ?? "HomePort";
            return things > 1
                ? $"{who} {counted.Verb} {things.ToString(CultureInfo.InvariantCulture)} {Plural(counted.Noun)}"
                : $"{who} {counted.Verb} {Article(counted.Noun)} {counted.Noun} {HumanText.Count(total, "time")}";
        }

        return $"{Describe(family, username)} {HumanText.Count(total, "time")}";
    }

    /// <summary>
    /// What an action counts as when entries are folded together: a widget's own settings page (homepage.plex.update) and
    /// the homepage list's switch (homepage.update) both change a homepage widget; anything else is its own kind.
    /// </summary>
    public static string Family(string action)
    {
        var parts = action.Split('.');
        return parts is ["homepage", "update"] or ["homepage", _, "update"] or ["homepage", "unifi"] ? "homepage.update" : action;
    }

    /// <summary>
    /// Entries the Overview never folds into a run of changes: anything about access, sign-in or secrets. Groups, single
    /// sign-on, app sign-on, the gate, the directory, settings, email, the audit log, the command line and imports; every
    /// sign-in entry but a failed one (those fold into "3 failed sign-ins", still shown as failures); every change to
    /// people except an ordinary edit or new account (one that changes a group, a password, a lock or admin rights stands
    /// alone, and so does a new account in the Admin or Co-Admin group or whose group the entry doesn't say); and any
    /// change that names a password, key, token, secret or certificate, in words or as a field name (apiKey, client_secret).
    /// </summary>
    public static bool StandsAlone(string action, string? detail)
    {
        if (CreationActions.Contains(action))
        {
            // UserFormSave and the users API write "...; in group 4", invites "... in group 4; ip=...".
            if (detail is null || CreatedIn().Match(detail) is not { Success: true } created ||
                !int.TryParse(created.Groups[1].ValueSpan, System.Globalization.NumberStyles.None, CultureInfo.InvariantCulture, out var group) ||
                group <= OwnWaters.Identity.GroupLevels.CoAdmin)
            {
                return true;
            }

            detail = detail.Remove(created.Index, created.Length);
        }

        if (StandaloneAreas.Any(area => action.StartsWith(area, StringComparison.OrdinalIgnoreCase)) ||
            action.Equals("homepage.customca", StringComparison.OrdinalIgnoreCase) ||
            (action.StartsWith("signin.", StringComparison.OrdinalIgnoreCase) && !action.Equals("signin.failed", StringComparison.OrdinalIgnoreCase)) ||
            (action.StartsWith("user.", StringComparison.OrdinalIgnoreCase) &&
                !action.Equals("user.update", StringComparison.OrdinalIgnoreCase) && !action.Equals("user.create", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return detail is not null && (Secret().IsMatch(detail) ||
            (action.StartsWith("user.", StringComparison.OrdinalIgnoreCase) && Privilege().IsMatch(detail)));
    }

    // New accounts, with the group they start in.
    private static readonly HashSet<string> CreationActions = new(StringComparer.OrdinalIgnoreCase) { "user.create", "invite.redeem" };

    private static readonly string[] StandaloneAreas =
        ["group.", "oidc.", "sso.", "gate.", "ldap.", "certificate.", "config.", "mail.", "audit.", "admin-cli.", "import.", "session.", "selfservice.", "database.export", "database.restore"];

    // A secret's name as a word ("password", "API key", "KEY") or as part of a field name: camelCase ("apiKey",
    // "clientSecret", "bindPassword", "piholeToken") or snake_case ("api_key"). Not inside a word: "Keycloak", "monkey".
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?<![A-Za-z])(?:[Pp]assword|PASSWORD|[Kk]ey|KEY|[Tt]oken|TOKEN|[Ss]ecret|SECRET|[Cc]ertificate|CERTIFICATE)[Ss]?(?![a-z])" +
        @"|(?<=[a-z0-9])(?:Password|Key|Token|Secret|Certificate)s?(?![a-z])" +
        @"|\bCA\b")]
    private static partial System.Text.RegularExpressions.Regex Secret();

    [System.Text.RegularExpressions.GeneratedRegex(@"\bin group ([0-9]+)\b")]
    private static partial System.Text.RegularExpressions.Regex CreatedIn();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(group|group_id|locked|disabled|admin|two-factor)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Privilege();

    // Kinds whose entries are about one thing each, so several read as "changed 3 tabs".
    private static (string Verb, string Noun)? Counted(string family)
    {
        if (family.Equals("homepage.update", StringComparison.OrdinalIgnoreCase))
        {
            return ("changed", "homepage widget");
        }

        var dot = family.LastIndexOf('.');
        if (dot <= 0 || family[..dot].Contains('.', StringComparison.Ordinal))
        {
            return null;
        }

        var noun = family[..dot].Replace('-', ' ');
        noun = Nouns.GetValueOrDefault(noun, noun);
        return family[(dot + 1)..].ToLowerInvariant() switch
        {
            "create" => ("added", noun),
            "update" => ("changed", noun),
            "delete" => ("deleted", noun),
            _ => null,
        };
    }

    // "an invite", "an uptime kuma", but "a user", "a unifi": a "u" sounds like "you" before a consonant and a vowel.
    private static string Article(string noun)
    {
        var word = noun.ToLowerInvariant();
        if (word.Length == 0 || !"aeiou".Contains(word[0], StringComparison.Ordinal))
        {
            return "a";
        }

        return word.Length >= 3 && word[0] == 'u' && !"aeiou".Contains(word[1], StringComparison.Ordinal) && "aeiou".Contains(word[2], StringComparison.Ordinal)
            ? "a"
            : "an";
    }

    private static string Phrase(string action)
    {
        if (Phrases.TryGetValue(action, out var phrase))
        {
            return phrase;
        }

        var dot = action.LastIndexOf('.');
        var area = dot > 0 ? action[..dot].Replace('.', ' ') : action;
        var verb = dot > 0 ? action[(dot + 1)..].ToLowerInvariant() : string.Empty;
        // A one-word area is a thing ("changed a tab"); a nested one is a settings page ("the homepage plex settings").
        var nested = area.Contains(' ', StringComparison.Ordinal);
        area = Nouns.GetValueOrDefault(area, area);
        return verb switch
        {
            "create" => $"added {Article(area)} {area}",
            "update" or "settings" => nested || verb == "settings" ? $"changed the {area} settings" : $"changed {Article(area)} {area}",
            "delete" => $"deleted {Article(area)} {area}",
            "reorder" => $"reordered the {Plural(area)}",
            _ when AuditOutcomes.Failed(action) => $"was refused ({action})",
            _ => $"did {action}",
        };
    }

    private static string Plural(string noun) =>
        noun.EndsWith('s') ? noun : noun.EndsWith('y') ? noun[..^1] + "ies" : noun + "s";
}
