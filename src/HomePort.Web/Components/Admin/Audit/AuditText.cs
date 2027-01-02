using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HumanText = HomePort.Web.Admin.Overview.HumanText;

namespace HomePort.Web.Components.Admin.Audit;

/// <summary>One area of the audit log (the action key's prefix), as the page names and draws it.</summary>
internal sealed record AuditArea(string Prefix, string Label, string Icon);

/// <summary>
/// The audit log in words: action keys as phrases ("homepage.update" is "Changed homepage widget"), an area with an icon
/// for each, and details without ids, C# booleans or group numbers. The stored entries and the CSV export keep the
/// original text; this is only how the page shows it.
/// </summary>
internal static partial class AuditText
{
    /// <summary>The filter chips, in this order. A prefix without a dot also covers its relatives (bookmark-category.*).</summary>
    public static IReadOnlyList<AuditArea> Areas { get; } =
    [
        new("signin.", "Sign-in", MudBlazor.Icons.Material.Outlined.Login),
        new("user.", "Users", MudBlazor.Icons.Material.Outlined.Person),
        new("session.", "Sessions", MudBlazor.Icons.Material.Outlined.Devices),
        new("oidc.", "Single sign-on", MudBlazor.Icons.Material.Outlined.Key),
        new("sso.", "App sign-on", MudBlazor.Icons.Material.Outlined.VpnKey),
        new("apitoken.", "API tokens", MudBlazor.Icons.Material.Outlined.Token),
        new("api.", "Admin API", MudBlazor.Icons.Material.Outlined.SmartToy),
        new("setup.", "Setup", MudBlazor.Icons.Material.Outlined.RocketLaunch),
        new("plan.", "Agent plans", MudBlazor.Icons.Material.Outlined.FactCheck),
        new("logbook.", "Logbook", MudBlazor.Icons.Material.Outlined.Sensors),
        new("tab.", "Tabs", MudBlazor.Icons.Material.Outlined.Tab),
        new("category.", "Categories", MudBlazor.Icons.Material.Outlined.Category),
        new("group.", "Groups", MudBlazor.Icons.Material.Outlined.Groups),
        new("homepage.", "Homepage", MudBlazor.Icons.Material.Outlined.Dashboard),
        new("bookmark", "Bookmarks", MudBlazor.Icons.Material.Outlined.Bookmarks),
        new("announcement.", "Announcements", MudBlazor.Icons.Material.Outlined.Campaign),
        new("gate.", "Gate", MudBlazor.Icons.Material.Outlined.Shield),
        new("https.", "HTTPS", MudBlazor.Icons.Material.Outlined.Https),
        new("certificate.", "Certificates", MudBlazor.Icons.Material.Outlined.WorkspacePremium),
        new("config.", "Settings", MudBlazor.Icons.Material.Outlined.Settings),
        new("ldap.", "Directory", MudBlazor.Icons.Material.Outlined.AccountTree),
        new("speedtest.", "Speed test", MudBlazor.Icons.Material.Outlined.Speed),
        new("invite.", "Invites", MudBlazor.Icons.Material.Outlined.PersonAdd),
        new("chat.", "Chat", MudBlazor.Icons.Material.Outlined.Forum),
        new("healthchecks.", "Health checks", MudBlazor.Icons.Material.Outlined.MonitorHeart),
        new("shuckstop.", "ShuckStop", MudBlazor.Icons.Material.Outlined.Storage),
        new("import.", "Import", MudBlazor.Icons.Material.Outlined.Upload),
        new("audit.", "Audit log", MudBlazor.Icons.Material.Outlined.ManageSearch),
        new("alerts.", "Security alerts", MudBlazor.Icons.Material.Outlined.NotificationsActive),
        new("admin-cli.", "Command line", MudBlazor.Icons.Material.Outlined.Terminal),
        new("database.", "Database", MudBlazor.Icons.Material.Outlined.Backup),
    ];

    private static readonly AuditArea Other = new(string.Empty, "Other", MudBlazor.Icons.Material.Outlined.History);

    private static readonly Dictionary<string, string> Phrases = new(StringComparer.Ordinal)
    {
        ["signin.ok"] = "Signed in",
        ["signin.failed"] = "Sign-in failed",
        [Auth.LocalAccount.UsedAction] = "Signed in with the Local account",
        [Auth.LocalAccount.WrongCodeAction] = "Right Local account password, wrong code",
        [Auth.LocalAccount.DeletedAction] = "Deleted the Local account",
        [Auth.LocalAccount.RenewedAction] = "Set up the Local account again",
        [Auth.LocalAccount.PasswordAction] = "Changed the Local account's password",
        ["signin.blocked"] = "Sign-in locked out after failures",
        ["signin.oidc"] = "Signed in with single sign-on",
        ["signin.recovery-code"] = "Signed in with a recovery code",
        ["signin.directory-refused"] = "Directory sign-in refused",
        ["signin.stale-password-refused"] = "Old directory password refused",
        ["signin.directory-denied"] = "Directory sign-in refused by group mapping",
        ["signin.directory-collision"] = "Directory account not created",
        ["signin.2fa-unreadable"] = "Two-factor secret unreadable",
        ["signin.2fa-malformed"] = "Two-factor secret damaged",
        ["signin.background"] = "Changed sign-in background",
        ["user.create"] = "Added user",
        ["user.update"] = "Changed user",
        ["user.delete"] = "Deleted user",
        [HomePort.Data.AdminEmailChanges.Action] = "Changed an Admin's or Co-Admin's email address",
        ["user.password-reset"] = "Reset password",
        ["user.2fa.on"] = "Turned on two-factor sign-in",
        ["user.2fa.off"] = "Turned off two-factor sign-in",
        [Auth.RecoveryCodes.RenewedAction] = "Made new recovery codes",
        ["user.2fa.reset"] = "Reset two-factor sign-in",
        ["user.screen-lock"] = "Locked the screen",
        ["user.screen-unlock"] = "Unlocked the screen",
        ["user.signout-all"] = "Signed someone out everywhere",
        ["user.session.revoke"] = "Ended someone's session",
        ["user.directory-link"] = "Linked account to the directory",
        ["user.directory-unlink"] = "Made account local (directory unlinked)",
        ["user.links-removed"] = "Removed single sign-on links",
        ["user.sso-link"] = "Linked single sign-on",
        ["user.avatar.upload"] = "Uploaded profile picture",
        ["user.avatar.remove"] = "Removed profile picture",
        ["user.plex.link"] = "Linked Plex account",
        ["user.plex.unlink"] = "Unlinked Plex account",
        ["session.revoke"] = "Ended a session",
        ["session.revoke-others"] = "Ended other sessions",
        ["oidc.link"] = "Linked single sign-on",
        ["oidc.link-admins"] = "Let single sign-on link admin accounts",
        ["oidc.provider"] = "Changed a single sign-on provider",
        ["oidc.global"] = "Changed who may sign in with single sign-on",
        ["oidc.ship-read-failed"] = "Couldn't read people and groups from SHIP",
        ["oidc.ship-read-works"] = "Could read people and groups from SHIP again",
        ["oidc.ship-on"] = "Turned on users and groups from SHIP",
        ["oidc.ship-off"] = "Turned off users and groups from SHIP",
        ["oidc.ship-held"] = "Changes from SHIP are waiting for an Admin",
        ["oidc.ship-match"] = "An Admin has to say whose account this is in SHIP",
        ["oidc.ship-approved"] = "Approved changes from SHIP",
        ["oidc.ship-frozen"] = "A group is missing from SHIP's answer",
        ["oidc.ship-levels"] = "Changed which SHIP groups give a level",
        ["oidc.admin-groups"] = "Let single sign-on make Admins or Co-Admins",
        ["oidc.link-start"] = "Confirmed linking a single sign-on account to an admin",
        ["oidc.connect-start"] = "Started connecting SHIP",
        ["oidc.connect-return"] = "Came back from SHIP's approval page",
        ["oidc.connect-other-ship"] = "Refused an answer from another SHIP",
        ["oidc.connect-done"] = "Connected SHIP",
        ["oidc.connect-refused"] = "Couldn't connect SHIP",
        ["oidc.connect-other-issuer"] = "SHIP's sign-in details named another SHIP",
        ["oidc.connect-reused"] = "SHIP says an approval was used twice",
        ["oidc.connect-secret-refused"] = "SHIP refuses the secret from connecting it",
        ["oidc.connect-mismatch"] = "SHIP's answer didn't match",
        ["oidc.connect-expired"] = "SHIP's approval ran out",
        ["oidc.lastAdminKept"] = "Kept the last admin",
        ["sso.plex.update"] = "Changed Plex sign-on",
        ["sso.jellyfin.update"] = "Changed Jellyfin sign-on",
        ["sso.seerr.update"] = "Changed Seerr sign-on",
        ["tab.create"] = "Added tab",
        ["tab.update"] = "Changed tab",
        ["tab.delete"] = "Deleted tab",
        ["tab.reorder"] = "Reordered tabs",
        ["tab.image.upload"] = "Uploaded tab image",
        ["tab.image.delete"] = "Deleted tab image",
        ["database.backup"] = "Backed up the database",
        ["database.backup.download"] = "Downloaded a database backup",
        ["database.backup.delete"] = "Deleted a database backup",
        ["database.backup.settings"] = "Changed backup schedule and retention",
        ["database.backup.prune"] = "Deleted old database backups",
        ["database.export"] = "Made an encrypted export",
        ["database.export.download"] = "Downloaded an encrypted export",
        ["database.restore.preview"] = "Opened a backup archive to restore",
        ["database.restore.rejected"] = "Backup archive refused",
        ["database.restore.rehearsal"] = "Rehearsed a restore",
        ["database.restore.rehearsal.failed"] = "Restore rehearsal found problems",
        ["database.restore.staged"] = "Staged a restore for the next start",
        ["database.restore.cancel"] = "Cancelled a staged restore",
        ["database.restore"] = "Restored from a backup archive",
        ["database.restore.failed"] = "A staged restore failed",
        ["database.journal"] = "Changed database journal mode",
        ["category.create"] = "Added category",
        ["category.update"] = "Changed category",
        ["category.delete"] = "Deleted category",
        ["category.reorder"] = "Reordered categories",
        ["group.create"] = "Added group",
        ["group.update"] = "Changed group",
        ["group.delete"] = "Deleted group",
        ["homepage.update"] = "Changed homepage widget",
        ["homepage.test"] = "Tested homepage app connection",
        ["homepage.reorder"] = "Reordered homepage widgets",
        ["homepage.customca"] = "Changed custom certificate",
        ["homepage.pause"] = "Paused downloads",
        ["homepage.resume"] = "Resumed downloads",
        ["homepage.download"] = "Sent a search result to download",
        ["homepage.unifi"] = "Changed UniFi widget",
        ["bookmark.create"] = "Added bookmark",
        ["bookmark.update"] = "Changed bookmark",
        ["bookmark.delete"] = "Deleted bookmark",
        ["bookmark.reorder"] = "Reordered bookmarks",
        ["bookmark-category.create"] = "Added bookmark category",
        ["bookmark-category.update"] = "Changed bookmark category",
        ["bookmark-category.delete"] = "Deleted bookmark category",
        ["bookmark-category.reorder"] = "Reordered bookmark categories",
        ["bookmarks.settings"] = "Changed bookmark settings",
        ["announcement.create"] = "Added announcement",
        ["announcement.update"] = "Changed announcement",
        ["announcement.delete"] = "Deleted announcement",
        ["gate.settings"] = "Changed forward auth",
        ["gate.proxy"] = "Changed built-in gate",
        ["gate.app.create"] = "Added gated app",
        ["gate.app.update"] = "Changed gated app",
        ["gate.app.delete"] = "Deleted gated app",
        ["gate.app.public"] = "Made gated app public",
        ["gate.app.public-paths"] = "Made paths of gated app public",
        ["gate.app.maybe-public-paths"] = "Changed paths of gated app that may now be public",
        ["gate.app.lan-paths"] = "Opened paths of gated app on the LAN",
        ["gate.import"] = "Imported gate rules",
        ["certificate.install"] = "Added a certificate",
        ["certificate.renew"] = "Renewed a certificate",
        ["certificate.expiring"] = "Certificate expires soon",
        ["certificate.unusable"] = "Certificate can't be used",
        ["certificate.chain"] = "Changed a certificate's intermediates",
        ["certificate.request"] = "Made a certificate signing request",
        ["certificate.request-cancel"] = "Cancelled a certificate signing request",
        ["certificate.request-expired"] = "A certificate signing request ran out",
        ["certificate.drop-previous"] = "Deleted a previous certificate",
        ["certificate.remove"] = "Removed a certificate",
        ["certificate.choices"] = "Changed which certificate is used",
        ["config.update"] = "Changed settings",
        ["config.apikey"] = "Generated a new API key",
        ["config.tls-weakened"] = "Saved weaker TLS settings",
        ["alerts.settings"] = "Changed security alerts",
        ["alerts.source-off"] = "Switched off an app's alerts",
        ["alerts.test"] = "Sent a test security alert",
        ["alerts.test.failed"] = "Test security alert failed",
        ["alerts.delivery-failed"] = "Security alert not delivered",
        ["ldap.ca"] = "Changed directory certificate",
        [Auth.SignInChanges.ByTokenAction] = "Changed how people sign in, with an API token",
        ["ldap.groups"] = "Changed directory group mapping",
        ["ldap.groups-preview"] = "Tested directory groups",
        ["ldap.lastAdminKept"] = "Kept the last admin",
        ["speedtest.settings"] = "Changed speed test",
        ["speedtest.clear"] = "Cleared speed test results",
        ["invite.create"] = "Made an invite",
        ["invite.delete"] = "Deleted an invite",
        ["invite.settings"] = "Changed invites",
        ["invite.redeem"] = "Created an account with an invite",
        ["invite.redeem-rejected"] = "Invite code refused",
        ["invite.email-error"] = "Invite email not sent",
        ["chat.settings"] = "Changed chat",
        ["chat.delete"] = "Deleted a chat message",
        ["chat.clear"] = "Deleted all chat messages",
        ["healthchecks.settings"] = "Changed health checks",
        ["healthchecks.run"] = "Ran health checks",
        ["shuckstop.settings"] = "Changed ShuckStop",
        ["shuckstop.run"] = "Checked drive deals",
        ["shuckstop.run-failed"] = "Drive deal check failed",
        ["import.organizr"] = "Imported from Organizr",
        ["import.secret-delete"] = "Deleted an unused imported secret",
        ["audit.export"] = "Exported the audit log",
        ["audit.retention"] = "Changed audit log retention",
        ["audit.prune"] = "Deleted old audit entries",
        ["admin-cli.list-admins"] = "Listed admins",
        ["admin-cli.setup-token"] = "Read the setup token",
        ["admin-cli.refused"] = "Command refused",
        ["apitoken.create"] = "Made an API token",
        ["apitoken.revoke"] = "Revoked an API token",
        ["apitoken.clear"] = "Cleared ended API tokens",
        ["apitoken.refused"] = "API token refused",
        ["apitoken.create-high"] = "Made a HIGH-RISK API token (admin:high)",
        ["apitoken.extend"] = "Extended an API token",
        ["apitoken.extend-high"] = "Extended a HIGH-RISK API token (admin:high)",
        ["apitoken.update"] = "Changed an API token's permissions or networks",
        ["apitoken.widened"] = "Widened an API token's access",
        ["apitoken.never-expires"] = "Let an API token never expire",
        ["apitoken.trust-on"] = "Let an API token apply its changes without approval",
        ["apitoken.trust-off"] = "Required approval from an API token again",
        ["apitoken.trusted-apply"] = "Change applied without approval",
        ["stepup.update"] = "Changed how sensitive actions are confirmed",
        ["stepup.weaken"] = "Loosened how sensitive actions are confirmed",
        ["settings.repair"] = "Saved settings again that couldn't be read",
        ["stepup.confirm"] = "Confirmed it's them with single sign-on",
        ["https.update"] = "Changed HomePort's own https",
        ["https.reset"] = "Turned HomePort's own https off",
        ["address.update"] = "Changed address and network settings",
        ["address.confirm"] = "Confirmed the new address and network settings",
        ["address.undo"] = "Address and network change undone",
        ["address.reset"] = "Address and network settings back to Compose",
        ["api.refused"] = "Admin API call refused",
        ["api.reads"] = "Read through the admin API",
        ["system.restart"] = "Restarted HomePort",
        ["setup.complete"] = "Set up HomePort with the setup token",
        ["plan.create"] = "Made an agent plan",
        ["plan.apply"] = "Approved and applied an agent plan",
        ["plan.reject"] = "Rejected an agent plan",
        ["plan.cancel"] = "Cancelled an agent plan",
        ["logbook.source.register"] = "A Logbook source registered",
        ["logbook.source.approve"] = "Approved a Logbook source",
        ["logbook.source.revoke"] = "Revoked a Logbook source",
        ["logbook.source.disconnect"] = "A Logbook source disconnected itself",
        ["logbook.source.rotate"] = "A Logbook source replaced its key",
        ["logbook.settings"] = "Changed the Logbook settings",
        ["logbook.prune"] = "Deleted old Logbook entries",
    };

    // Media requests from the homepage widgets: homepage.request.<verb>.
    private static readonly Dictionary<string, string> RequestVerbs = new(StringComparer.Ordinal)
    {
        ["create"] = "Requested media",
        ["approve"] = "Approved a media request",
        ["deny"] = "Declined a media request",
        ["delete"] = "Deleted a media request",
    };

    /// <summary>Every action with words of its own here; the Overview has some for each of them too (<c>ActivityText</c>).</summary>
    internal static IReadOnlyCollection<string> KnownActions => Phrases.Keys;

    public static AuditArea AreaOf(string action) => Areas.FirstOrDefault(a => action.StartsWith(a.Prefix, StringComparison.Ordinal)) ?? Other;

    /// <summary>"Changed homepage widget" for <c>homepage.update</c>; unknown keys read as "Area: verb words".</summary>
    public static string Describe(string action)
    {
        if (Phrases.TryGetValue(action, out var phrase))
        {
            return phrase;
        }

        var parts = action.Split('.');
        if (parts is ["homepage", "request", var verb])
        {
            return RequestVerbs.TryGetValue(verb, out var request) ? request : $"Media request: {Words(verb)}";
        }

        // homepage.<widget>.update, sso.<app>.update and the like.
        if (parts is [var area, var thing, "update"] && area is "homepage" or "sso")
        {
            return area == "homepage" ? $"Changed {Capitalise(thing)} widget" : $"Changed {Capitalise(thing)} sign-on";
        }

        var known = AreaOf(action);
        var rest = parts.Length > 1 ? string.Join(' ', parts.Skip(1).Select(Words)) : Words(action);
        return known == Other ? Capitalise(rest) : $"{known.Label}: {rest}";
    }

    /// <summary>
    /// Through what a change came in (<see cref="AuditEntry.Via"/>), in words: "with API token 12", "on the command
    /// line". Null for an admin page (the usual way, so it isn't said) and for entries that don't record it.
    /// </summary>
    public static string? Via(string? via) => via?.Split(':', 2) switch
    {
        ["api", var id] => $"with API token {id}",
        ["api"] => "through the admin API",
        ["mcp", var id] => $"through MCP with API token {id}",
        ["cli"] => "on the command line",
        ["setup"] => "with the setup token",
        ["plan", var id] => $"in plan {id}",
        _ => null,
    };

    /// <summary>
    /// Who did it: the (redacted) username; "HomePort" for the jobs HomePort runs by itself (<see cref="SystemActions"/>);
    /// "Unknown account" for a sign-in recorded without one (the name typed matched no account, and isn't kept: it is
    /// sometimes a password); "No user" for anything else recorded without one.
    /// </summary>
    public static string Who(string action, string? username) =>
        AuditRedaction.Redact(username) is { Length: > 0 } name ? name
        : SystemActions.Contains(action) ? "HomePort"
        : action.StartsWith("signin.", StringComparison.Ordinal) ? UnknownAccount
        : "No user";

    public const string UnknownAccount = "Unknown account";

    // Written by HomePort itself, never on someone's behalf.
    private static readonly HashSet<string> SystemActions = new(StringComparer.Ordinal) { "audit.prune", "certificate.request-expired", "certificate.expiring", "certificate.unusable" };

    // The areas whose "group N" is who may see something (a widget's or a tab's threshold). Anywhere else, like a
    // group mapping or an account's group, it's the one group someone is put in.
    private static readonly string[] VisibilityAreas = ["homepage.", "tab.", "category.", "bookmark", "gate."];

    /// <summary>
    /// The detail without the bits that read like code: "User 5 'bob': email" is "User 'bob': email", "enabled True" is
    /// "turned on", "group 4" is who can see it for a widget or tab and the group's name for an account or a group
    /// mapping, "group 4 to 3" is "group: User → Power User", "method=local ip=…" is "Password · from …" ("Password ·
    /// this computer" for a loopback address). With <paramref name="widgetTitles"/> (widget type → title), "Homepage
    /// widget 'customhtml01'" is "Custom HTML 1".
    /// </summary>
    public static string Detail(string action, string? detail, IReadOnlyDictionary<int, string> groupNames, IReadOnlyDictionary<string, string>? widgetTitles = null)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return string.Empty;
        }

        if (action == "gate.import" && ImportCounts(detail) is { } import)
        {
            return ImportWords(import);
        }

        // Paths made public (GateAdmin.PathsDetail) are paths as typed, which the replacements below would change
        // (/api/True): only the app's id goes, as for any gated app, and only in the header, never inside a path.
        if (action is Gate.Proxy.GateAdmin.PublicPathsAction or Gate.Proxy.GateAdmin.MaybePublicPathsAction or Gate.Proxy.GateAdmin.LanPathsAction)
        {
            return IdBeforeName().Replace(detail, "$1 $2", 1);
        }

        var visibility = VisibilityAreas.Any(area => action.StartsWith(area, StringComparison.Ordinal));
        var gateApp = action.StartsWith("gate.app.", StringComparison.Ordinal);

        // A gated app made for a tab names the tab after the app (AppAddresses: "Gated app 3 'tv.example.com' (for tab
        // "TV")", maybe then ": trusted …"). The tab's name is a name too and stays exactly as written; the rest either
        // side of it reads as usual.
        if (gateApp && TabNote(detail) is { } tab)
        {
            return Detail(action, detail[..tab.Start], groupNames, widgetTitles) + detail[tab.Start..tab.End] + Detail(action, detail[tab.End..], groupNames, widgetTitles);
        }

        // Quoted parts are names ('True story', 'Bob's group 4'), which come from people, directories and identity
        // providers: they stay exactly as written.
        var parts = Quoted().Split(IdBeforeName().Replace(detail, "$1 $2"));
        for (var i = 0; i < parts.Length; i += 2)
        {
            var text = EnabledFlag().Replace(gateApp ? AuditGateFields.Words(parts[i]) : parts[i], m => m.Groups[1].Value == "True" ? "turned on" : "turned off");
            text = Flag().Replace(text, m => m.Groups[1].Value == "True" ? "on" : "off");
            text = GroupChange().Replace(text, m => Level(m.Groups[1].Value) is { } from && Level(m.Groups[2].Value) is { } to
                ? $"group: {ShortGroupName(from, groupNames)} → {ShortGroupName(to, groupNames)}"
                : m.Value);
            text = GroupLevel().Replace(text, m => Level(m.Groups[2].Value) is { } level
                ? m.Groups[1].Length > 0 ? "group to " + GroupName(level, groupNames)
                    : visibility ? "visible to " + Visibility(level, groupNames)
                    : GroupName(level, groupNames)
                : m.Value);
            text = FieldName().Replace(text, m => m.Groups[1].Length == 0 && !visibility ? "group" : "who sees it");
            text = MethodAndAddress().Replace(text, m => $"{Method(m.Groups[1].Value)} · {Address(m.Groups[2].Value)}");
            text = AtHomeAddress().Replace(text, m => $" · at the server's address {m.Groups[1].Value}");
            text = SignInMethod().Replace(text, m => Method(m.Groups[1].Value));
            parts[i] = ClientAddress().Replace(text, m => Address(m.Groups[1].Value));
        }

        // "Signed in with entra" under "Signed in with single sign-on": the provider is what's left to say.
        var words = SignedInWith().Replace(string.Concat(parts), m => ProviderName(m.Groups[2].Value));

        // A widget's type is HomePort's own id, never something typed, so its title can replace it.
        return widgetTitles is null ? words
            : WidgetType().Replace(words, m => widgetTitles.TryGetValue(m.Groups[1].Value, out var title) ? title : m.Value);
    }

    private static int? Level(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var level) ? level : null;

    /// <summary>What a <c>gate.import</c> entry counts (GateImport writes "Imported gate rules: 3 added, 0 updated, 1 unchanged, LAN networks replaced").</summary>
    internal static (int Added, int Updated, int Unchanged, bool LanReplaced)? ImportCounts(string? detail) =>
        detail is not null && GateImportDetail().Match(detail) is { Success: true } match &&
        Level(match.Groups[1].Value) is { } added && Level(match.Groups[2].Value) is { } updated && Level(match.Groups[3].Value) is { } unchanged
            ? (added, updated, unchanged, match.Groups[4].Success)
            : null;

    // "3 apps added, LAN networks replaced", "1 app updated, 2 unchanged", "nothing changed".
    private static string ImportWords((int Added, int Updated, int Unchanged, bool LanReplaced) import)
    {
        var parts = new List<string>();
        foreach (var (count, verb) in new[] { (import.Added, "added"), (import.Updated, "updated"), (import.Unchanged, "unchanged") })
        {
            if (count > 0)
            {
                parts.Add(parts.Count == 0 ? $"{HumanText.Count(count, "app")} {verb}" : $"{count.ToString(CultureInfo.InvariantCulture)} {verb}");
            }
        }

        if (import.LanReplaced)
        {
            parts.Add("LAN networks replaced");
        }

        return parts.Count == 0 ? "nothing changed" : string.Join(", ", parts);
    }

    private static string ShortGroupName(int id, IReadOnlyDictionary<int, string> groupNames) =>
        groupNames.TryGetValue(id, out var name) ? name : "a group that no longer exists";

    private static string GroupName(int id, IReadOnlyDictionary<int, string> groupNames) =>
        groupNames.TryGetValue(id, out var name) ? $"the {name} group"
        : id == GroupLevels.AnySignedIn ? "anyone signed in"
        : "a group that no longer exists";

    // TODO: switch to the shared GroupLabels helper (Components/Admin/GroupLabels.cs) once it lands.
    private static string Visibility(int level, IReadOnlyDictionary<int, string> groupNames) => level switch
    {
        GroupLevels.Admin => "admins only",
        GroupLevels.AnySignedIn => "anyone signed in",
        GroupLevels.Guest => "everyone, including guests",
        _ => groupNames.TryGetValue(level, out var name) ? $"{name} and up" : "a group that no longer exists",
    };

    private static string Method(string method) => method switch
    {
        Auth.PasswordSignIn.LocalMethod => "Password",
        Auth.LocalAccount.Method => "Local account",
        Auth.PasswordSignIn.LdapMethod => "Directory password",
        _ when method.StartsWith("oidc:", StringComparison.Ordinal) => $"{ProviderName(method["oidc:".Length..])}",
        _ => Capitalise(method),
    };

    private static string ProviderName(string id) => Auth.Oidc.OidcPresets.Find(id)?.DefaultName ?? id;

    // "this computer" for the machine HomePort runs on (a browser on the server itself, or a proxy there that didn't
    // pass the address on); "from 192.0.2.7" for anything else.
    private static string Address(string ip) =>
        System.Net.IPAddress.TryParse(ip, out var address) && System.Net.IPAddress.IsLoopback(address) ? "this computer" : $"from {ip}";

    private static string Words(string key) => key.Replace('-', ' ').Replace('_', ' ');

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // "User 5 'bob'", "Bookmark category 12 'Media'", "Gated app 3 'app.example.com'". A name may hold apostrophes: it
    // runs to the quote that ends the detail or comes just before a colon (AdminAudit.Describe writes "'name': fields"),
    // a new account's "; in group 4" (AdminAudit.InGroup) at the very end, or an invite redemption's whole metadata
    // (InviteRules: " created with invite 3 (1 of 5 used); in group 4; ip=…"), also at the very end, so the same words
    // inside a name never end it. An address never holds an apostrophe, so "ip=…" can't swallow the one closing a name.
    [GeneratedRegex(@"\b([A-Z][a-z]+(?: [a-z]+)?) [0-9]+ ('.*?'(?=:|; in group [0-9]+$| created with invite [0-9]+ \([0-9]+ of [0-9]+ used\)(?:; in group [0-9]+)?; ip=[^\s']*$|$))")]
    private static partial Regex IdBeforeName();

    // Split keeps the captured names, so they're the odd parts.
    [GeneratedRegex(@"('.*?'(?=:|; in group [0-9]+$| created with invite [0-9]+ \([0-9]+ of [0-9]+ used\)(?:; in group [0-9]+)?; ip=[^\s']*$|$))")]
    private static partial Regex Quoted();

    /// <summary>
    /// Where the tab's name after a gated app made for it is (" (for tab "TV")"), or null. It runs to the last quote and
    /// parenthesis, which HomePort's own text after it (": trusted with …") never holds.
    /// </summary>
    private static (int Start, int End)? TabNote(string detail)
    {
        var start = detail.IndexOf(" (for tab \"", StringComparison.Ordinal);
        var end = start < 0 ? -1 : detail.LastIndexOf("\")", StringComparison.Ordinal);
        return end > start ? (start, end + 2) : null;
    }

    [GeneratedRegex(@"\benabled (True|False)\b")]
    private static partial Regex EnabledFlag();

    [GeneratedRegex(@"\b(True|False)\b")]
    private static partial Regex Flag();

    [GeneratedRegex(@"\bgroup (to )?([0-9]+)\b")]
    private static partial Regex GroupLevel();

    // An account moved from one group to another (UserForm, the users API).
    [GeneratedRegex(@"\bgroup ([0-9]+) to ([0-9]+)\b")]
    private static partial Regex GroupChange();

    // Field names from the Organizr-compatible API.
    [GeneratedRegex(@"\bgroup_id(_max)?(?:, group_id_max)?\b")]
    private static partial Regex FieldName();

    [GeneratedRegex(@"^Homepage widget '([a-z0-9-]+)'")]
    private static partial Regex WidgetType();

    [GeneratedRegex(@"\bmethod=(\S+)")]
    private static partial Regex SignInMethod();

    [GeneratedRegex(@"\bip=(\S+)")]
    private static partial Regex ClientAddress();

    [GeneratedRegex(@"^(Signed in with|Linked) ([a-z]+)$")]
    private static partial Regex SignedInWith();

    [GeneratedRegex(@" at=([0-9a-fA-F.:]+)$")]
    private static partial Regex AtHomeAddress();

    [GeneratedRegex(@"\bmethod=(\S+) ip=(\S+)")]
    private static partial Regex MethodAndAddress();

    [GeneratedRegex(@"^Imported gate rules: ([0-9]+) added, ([0-9]+) updated, ([0-9]+) unchanged(, LAN networks replaced)?$")]
    private static partial Regex GateImportDetail();
}
