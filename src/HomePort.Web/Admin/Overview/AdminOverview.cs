using System.Diagnostics;
using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Backups;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin.Audit;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Health;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Settings;
using HomePort.Web.Tabs;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin.Overview;

/// <summary>A step of the Overview's setup checklist. <paramref name="Optional"/> steps don't keep the checklist open.</summary>
/// <param name="Key">What an Admin hides it by (<see cref="SetupChoices"/>); null when it can't be hidden.</param>
public sealed record SetupStep(string Title, string Hint, string Href, bool Done, bool Optional = false, string? Key = null);

public enum HealthLevel
{
    Ok,
    Neutral,
    Warn,
}

/// <summary>A line of the Overview's health card: "Version 1.2.0", "Homepage widgets: 2 aren't loading".</summary>
public sealed record HealthRow(string Label, string Value, HealthLevel Level = HealthLevel.Ok, string? Detail = null, string? Href = null, string? LinkText = null)
{
    /// <summary>Several things behind one row, each with the page that fixes it.</summary>
    public IReadOnlyList<(string Text, string Href)>? Items { get; init; }
}

/// <summary>An audit entry in words (<see cref="ActivityText"/>), secrets masked; <paramref name="Count"/> sign-ins folded into one.</summary>
public sealed record ActivityLine(DateTime Time, string Text, string? Detail, bool Failed, int Count = 1);

/// <summary>
/// What the admin Overview shows. Everything comes from the database, settings, local files and memory: no app or
/// identity provider is asked anything, so the page is fast and works while they're down. Admin-only facts (the
/// database, backups, two-factor sign-in of admins, the importer) are left out for co-admins.
/// </summary>
public sealed partial record AdminOverview(bool IsAdmin, IReadOnlyList<SetupStep> Setup, IReadOnlyList<HealthRow> Health, IReadOnlyList<ActivityLine> Activity)
{
    public const int ActivityCount = 10;

    /// <summary>How many of the newest audit entries the activity list reads, to fill its lines once sign-ins are folded.</summary>
    private const int ActivityScan = 300;
    public const string RepositoryUrl = "https://github.com/joshlove007/HomePort";
    public const string ReleasesUrl = RepositoryUrl + "/releases";
    private const int DetailLength = 140;

    /// <summary>Without automatic backups, how long the newest copy counts as a backup for the setup checklist.</summary>
    internal static readonly TimeSpan RecentBackup = TimeSpan.FromDays(30);

    /// <summary>How long after saving the backup settings the first automatic copy may take: a few of the scheduler's looks.</summary>
    internal static readonly TimeSpan FirstBackup = 4 * BackupScheduler.Tick;

    /// <summary>Every required step is done, so the checklist can go.</summary>
    public bool SetupDone => Setup.All(step => step.Done || step.Optional);

    /// <summary>How many optional steps an Admin hid and can show again.</summary>
    public int HiddenSteps { get; init; }

    /// <param name="caller">As they are now (<c>AdminPage.ResolveCallerAsync</c>).</param>
    /// <param name="withActivity">Also read the activity list (the page shows it; the admin API doesn't).</param>
    internal static async Task<AdminOverview> LoadAsync(IServiceProvider services, CurrentUser caller, bool withActivity, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var isAdmin = caller.GroupId == GroupLevels.Admin;
        var databasePath = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        var backup = isAdmin
            ? DatabaseBackups.List(db).Select(file => BackupCatalog.Stamp(file.Name) ?? file.Created).Where(made => !ClockAhead.IsAhead(made, now)).Select(made => (DateTime?)made).FirstOrDefault()
            : null;

        // Only enabled tabs are in the portal's menu (PortalMenu).
        var tabs = await db.Tabs.CountAsync(tab => tab.Enabled, cancellationToken);
        var widgetTypes = await db.HomepageItems.AsNoTracking().Where(item => item.Enabled).Select(item => item.Type).Distinct().ToListAsync(cancellationToken);
        var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var oidc = await OidcConfig.LoadAsync(settings, cancellationToken);
        var signinSaved = await db.Settings.AnyAsync(section => section.Name == SigninSettings.Section, cancellationToken);
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var gatedApps = await db.GatedApps.CountAsync(app => app.Enabled, cancellationToken);
        var sso = oidc.UsableProviders().Select(provider => provider.Preset.NameFor(provider.Settings)).ToList();
        // Admins only, like the Security alerts page.
        var alerts = isAdmin ? await SecurityAlertStatus.LoadAsync(services, cancellationToken) : null;

        // Without a homepage (Front door only, or an Admin said it isn't used) its widgets are neither a step nor a health row.
        var frontDoor = await PortalMode.IsFrontDoorAsync(settings, cancellationToken);
        var homepage = await HomepageTab.FindAsync(db, settings, cancellationToken);
        var homepageShown = homepage.Shown;
        var usesHomepage = !frontDoor && !homepage.Off;
        var choices = await SetupChoices.LoadAsync(settings, cancellationToken);
        var setup = new List<SetupStep>
        {
            new("Add your apps as tabs", tabs > 0 ? $"{HumanText.Count(tabs, "tab")} in the menu." : "Tabs are the apps in the portal's menu.", "/admin/tabs", tabs > 0),
        };
        if (usesHomepage)
        {
            setup.Add(new("Turn on homepage widgets",
                widgetTypes.Count == 0 ? "Live cards for media, downloads, calendars and more."
                    : homepageShown ? $"{HumanText.Count(widgetTypes.Count, "widget")} on."
                    : $"{HumanText.Count(widgetTypes.Count, "widget")} on, but no tab shows the homepage yet.",
                "/admin/homepage", widgetTypes.Count > 0 && homepageShown, Key: SetupChoices.Homepage));
        }

        setup.Add(new("Choose how people sign in", SignInHint(sso, ldap), "/admin/signin", sso.Count > 0 || ldap.UsedForSignIn || signinSaved));

        if (isAdmin)
        {
            var twoFactor = await UserSignIns.WithTwoFactorAsync(db, cancellationToken);
            // A second step proved by single sign-on counts too.
            var viaProvider = await db.Sessions.Where(s => s.SecondFactor == OidcAssurance.ByProvider).Select(s => s.UserId).Distinct().ToListAsync(cancellationToken);
            var adminsWithTwoFactor = await db.Users.CountAsync(user => user.GroupId == GroupLevels.Admin && !user.Disabled && (twoFactor.Contains(user.Id) || viaProvider.Contains(user.Id)), cancellationToken);
            setup.Add(new("Protect admins with two-factor sign-in",
                adminsWithTwoFactor > 0 ? $"{HumanText.Count(adminsWithTwoFactor, "admin")} with two-factor sign-in." : "Turn it on for your own account under Account › Security.",
                "/account/security", adminsWithTwoFactor > 0));

            setup.Add(new("Send security alerts somewhere",
                alerts!.Delivering ? $"{alerts.Summary}." : alerts.EventsOn == 0 ? "No alerts are switched on." : "Alerts are on but go nowhere: turn on email, a webhook or ntfy.",
                "/admin/security-alerts", alerts.Delivering || alerts.EventsOn == 0));

            var imported = await db.AuditLog.AnyAsync(entry => entry.Action == "import.organizr", cancellationToken);
            setup.Add(new("Bring in Organizr (optional)", imported ? "Imported from Organizr." : "Copies the tabs, users and settings of an Organizr install.",
                "/admin/import", imported, Optional: true, Key: SetupChoices.Import));

            // No key: hiding the import never hides this one.
            var backups = await BackupSettings.ReadAsync(settings, cancellationToken);
            var backupsSaved = await db.Settings.Where(section => section.Name == BackupSettings.Section).Select(section => (DateTime?)section.Updated).FirstOrDefaultAsync(cancellationToken);
            var (backedUp, backupHint) = BackupState(backups, backupsSaved, backup, now);
            setup.Add(new("Keep a backup", backupHint, "/admin/backups", backedUp));
        }

        setup.Add(new("Built-in gate (optional)",
            gate.ProxyEnabled ? $"On, for {HumanText.Count(gatedApps, "app")}." : "Puts HomePort's sign-in in front of other apps' hosts.",
            "/admin/gate", gate.ProxyEnabled, Optional: true, Key: SetupChoices.Gate));
        setup.RemoveAll(step => step.Key is SetupChoices.Import or SetupChoices.Gate && choices.Hides(step.Key));

        var health = new List<HealthRow>
        {
            VersionRow(services.GetRequiredService<UpdateCheck>().Notice, now),
            new("Running for", HumanText.Length(now - Started()), HealthLevel.Neutral),
        };

        if (isAdmin)
        {
            health.Add(new("Database", HumanText.Size(DatabaseBytes(databasePath)), HealthLevel.Neutral,
                backup is { } copied ? $"Last automatic copy {HumanText.Ago(copied, now)}" : "No automatic copy yet"));
            // Only on the page: the API and diagnostics answers, which get pasted elsewhere, don't name people here.
            if (withActivity && await AccountLookup.WrittenDifferentlyAsync(db, cancellationToken) is { Count: > 0 } alike)
            {
                health.Add(AlikeRow(alike));
            }

            health.Add(CredentialsRow(await CredentialReminders.FindAsync(db, services.GetRequiredService<HomepageWidgets>(), now, cancellationToken)));
        }

        if (usesHomepage)
        {
            var prints = await services.GetRequiredService<WidgetPrints>().ReadAllAsync(db, cancellationToken);
            health.Add(WidgetRow(widgetTypes, homepageShown, prints, services.GetRequiredService<WidgetHealth>(), services.GetRequiredService<HomepageWidgets>(), now));
        }
        if (SsoRow(oidc, services.GetRequiredService<EntraCertificate>(), now) is { } ssoRow)
        {
            health.Add(ssoRow);
        }

        if (alerts is not null)
        {
            health.Add(AlertsRow(alerts));
        }

        health.Add(services.GetRequiredService<GateConfig>().LoadProblem is not null
            ? new("Built-in gate", "Couldn't load its settings, so nobody gets in", HealthLevel.Warn, "Save an app or the gate to try again; HomePort's log says why.", "/admin/gate", "Check")
            : new("Built-in gate", gate.ProxyEnabled ? $"On, {HumanText.Count(gatedApps, "app")}" : "Off", HealthLevel.Neutral, Href: "/admin/gate", LinkText: "Gate"));

        if ((await Dock.DockApps.LoadAsync(settings, cancellationToken)).Damaged)
        {
            health.Add(new("Docked apps", "Can't be read, so nothing is docked", HealthLevel.Warn, "An Admin can set docking up again on the Tabs page.", "/admin/tabs", "Tabs"));
        }

        if (!withActivity)
        {
            return new AdminOverview(isAdmin, setup, health, []) { HiddenSteps = choices.HiddenOptional };
        }

        var entries = await db.AuditLog.AsNoTracking()
            .OrderByDescending(entry => entry.Time).ThenByDescending(entry => entry.Id)
            .Take(ActivityScan)
            .ToListAsync(cancellationToken);
        var groupNames = await db.Groups.AsNoTracking().ToDictionaryAsync(group => group.Id, group => group.Name, cancellationToken);

        var widgetTitles = services.GetRequiredService<HomepageWidgets>().All.ToDictionary(widget => widget.Type, widget => widget.Title, StringComparer.Ordinal);

        return new AdminOverview(isAdmin, setup, health, ActivityLines(entries, groupNames, now, widgetTitles)) { HiddenSteps = choices.HiddenOptional };
    }

    /// <summary>
    /// The latest changes and failures in words. Checks that change nothing (a frame check, a preview, a test email) are
    /// left out, and someone's successful sign-ins on one day the same way (password, directory, one provider) are one
    /// line ("bob signed in 9 times today") where the newest one was, with its details in words ("Password · this computer").
    /// Anything else one person (or nobody, for failed sign-ins) did of one kind (<see cref="ActivityText.Family"/>) with
    /// at most <see cref="BurstGap"/> between entries is one line too, naming what it touched: "bob changed 8 homepage
    /// widgets" with "Calendar, Custom HTML 1, Weather +5", "3 failed sign-ins (unknown account)" with "this computer".
    /// Failures are never folded into successes, so they stay in view, and changes to access, sign-in or secrets
    /// (<see cref="ActivityText.StandsAlone"/>) are never folded at all.
    /// </summary>
    internal static IReadOnlyList<ActivityLine> ActivityLines(IReadOnlyList<AuditEntry> newestFirst, IReadOnlyDictionary<int, string> groupNames, DateTime now,
        IReadOnlyDictionary<string, string>? widgetTitles = null)
    {
        var lines = new List<Fold>();
        var signIns = new Dictionary<(string?, DateOnly, string), Fold>();
        var bursts = new Dictionary<(string?, string), Fold>();
        // Widget settings pages name their widget by its title ("Plex settings"); the homepage list by its type.
        var widgetTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (type, title) in widgetTitles ?? new Dictionary<string, string>())
        {
            widgetTypes.TryAdd(title, type);
        }

        Fold Start(AuditEntry entry, string? user, string detail, bool signIn)
        {
            var fold = new Fold(entry, user, detail, signIn, widgetTypes);
            lines.Add(fold);
            return fold;
        }

        // A gate import's line already says how many apps it added or changed; its entry for each app joins it.
        (string? User, int Left, DateTime Time)? import = null;

        foreach (var entry in newestFirst.Where(entry => !QuietActions.Contains(entry.Action)))
        {
            var user = entry.Username is null ? null : AuditRedaction.Redact(entry.Username);
            if (import is { Left: > 0 } pending && entry.Action is "gate.app.create" or "gate.app.update" &&
                pending.User == user?.ToUpperInvariant() && pending.Time - entry.Time <= ImportGap)
            {
                import = pending with { Left = pending.Left - 1 };
                continue;
            }

            if (entry.Action == "gate.import" && AuditText.ImportCounts(entry.Detail) is { } counts)
            {
                import = (user?.ToUpperInvariant(), counts.Added + counts.Updated, entry.Time);
            }

            var detail = AuditText.Detail(entry.Action, AuditRedaction.Redact(entry.Detail), groupNames, widgetTitles);
            if (SignInActions.Contains(entry.Action))
            {
                var key = (user?.ToUpperInvariant(), DateOnly.FromDateTime(entry.Time), Method(entry));
                if (signIns.TryGetValue(key, out var day))
                {
                    day.Add(entry, detail);
                    continue;
                }

                if (lines.Count < ActivityCount)
                {
                    signIns[key] = Start(entry, user, detail, signIn: true);
                }

                continue;
            }

            // Changes to who may do what keep a line of their own, with their detail in full: folded, a promotion would
            // read as one more name in a list.
            if (ActivityText.StandsAlone(entry.Action, entry.Detail))
            {
                if (lines.Count < ActivityCount)
                {
                    Start(entry, user, detail, signIn: false);
                }

                continue;
            }

            var family = (user?.ToUpperInvariant(), ActivityText.Family(entry.Action));
            if (bursts.TryGetValue(family, out var burst) && burst.Oldest - entry.Time <= BurstGap)
            {
                burst.Add(entry, detail);
                continue;
            }

            // Once the list is full, older entries only count towards a line already in it.
            if (lines.Count < ActivityCount)
            {
                bursts[family] = Start(entry, user, detail, signIn: false);
            }
        }

        return [.. lines.Select(line => line.ToLine(now))];
    }

    /// <summary>The most time between two entries of one person's run of changes on the Overview.</summary>
    internal static readonly TimeSpan BurstGap = TimeSpan.FromMinutes(10);

    // An import writes its apps' entries and its own in one transaction, so they're seconds apart at most.
    private static readonly TimeSpan ImportGap = TimeSpan.FromMinutes(1);

    /// <summary>
    /// One Overview line while it's being gathered: its newest entry, how many more joined it and what they touched. Things
    /// are counted by what the stored entry says they are (Tab 4, the plex widget), so a renamed tab is still one tab; the
    /// line names each by its newest name.
    /// </summary>
    private sealed class Fold
    {
        private const int Named = 3;
        private readonly AuditEntry _newest;
        private readonly string? _user;
        private readonly string _detail;
        private readonly bool _signIn;
        private readonly Dictionary<string, string> _things = new(StringComparer.OrdinalIgnoreCase);
        private readonly IReadOnlyDictionary<string, string> _widgetTypes;
        private int _count;

        public Fold(AuditEntry newest, string? user, string detail, bool signIn, IReadOnlyDictionary<string, string> widgetTypes)
        {
            (_newest, _user, _detail, _signIn, _widgetTypes) = (newest, user, detail, signIn, widgetTypes);
            Add(newest, detail);
        }

        public DateTime Oldest { get; private set; }

        public void Add(AuditEntry entry, string detail)
        {
            _count++;
            Oldest = entry.Time;
            var thing = Thing(detail);
            // Entries come newest first, so the first name seen for a thing is its latest.
            _things.TryAdd(ThingKey(entry.Action, AuditRedaction.Redact(entry.Detail), thing), thing);
        }

        public ActivityLine ToLine(DateTime now)
        {
            var (newest, user, detail, signIn) = (_newest, _user, _detail, _signIn);
            var failed = AuditOutcomes.Failed(newest.Action);
            if (_count == 1)
            {
                return new(newest.Time, ActivityText.Describe(newest.Action, user), Shorten(detail), failed);
            }

            if (signIn)
            {
                return new(newest.Time, $"{ActivityText.Describe(newest.Action, user)} {HumanText.Count(_count, "time")}{Day(newest.Time, now)}",
                    Shorten(detail), failed, _count);
            }

            var things = _things.Values.Where(thing => thing.Length > 0).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var named = things.Count == 0 ? null
                : string.Join(", ", things.Take(Named)) + (things.Count > Named ? $" +{(things.Count - Named).ToString(CultureInfo.InvariantCulture)}" : string.Empty);
            return new(newest.Time, ActivityText.DescribeMany(ActivityText.Family(newest.Action), user, _count, Math.Max(_things.Count, 1)), Shorten(named ?? string.Empty), failed, _count);
        }

        // "Tab 4 'Sonarr'" is Tab 4 whatever it's called now, "Homepage widget 'plex'" the plex widget, and so is a widget
        // settings page's "Plex settings" (by the widget's title, else its name squashed like a type: "Pi-hole" is pihole);
        // anything else is its name in words.
        private string ThingKey(string action, string? stored, string thing) =>
            stored is null ? thing
            : StoredId().Match(stored) is { Success: true } id ? id.Groups[1].Value + " #" + id.Groups[2].Value
            : StoredWidget().Match(stored) is { Success: true } widget ? "widget " + widget.Groups[1].Value
            : ActivityText.Family(action) != "homepage.update" ? thing
            : _widgetTypes.TryGetValue(thing, out var type) ? "widget " + type
            : "widget " + new string([.. thing.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant)]);

        // What an entry's detail is about: "User 'bob': email" is bob, "Custom HTML 1: turned on" is Custom HTML 1, "Pi-hole
        // settings and password" is Pi-hole, a failed sign-in's "this computer" is itself.
        private static string Thing(string detail)
        {
            var head = detail.Split([": ", "; "], 2, StringSplitOptions.None)[0].Trim();
            if (NamedThing().Match(head) is { Success: true } name)
            {
                return name.Groups[1].Value;
            }

            var settings = head.IndexOf(" settings", StringComparison.Ordinal);
            return settings > 0 ? head[..settings] : head;
        }
    }

    // AdminAudit.Describe's "Tab 4 'Sonarr'", "Bookmark category 12 'Media'".
    [System.Text.RegularExpressions.GeneratedRegex(@"^([A-Z][a-z]+(?: [a-z]+)*) ([0-9]+) '")]
    private static partial System.Text.RegularExpressions.Regex StoredId();

    [System.Text.RegularExpressions.GeneratedRegex(@"^Homepage widget '([a-z0-9-]+)'")]
    private static partial System.Text.RegularExpressions.Regex StoredWidget();

    // "User 'bob'", "Bookmark category 'Media'": the quoted name is the thing.
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Z][a-z]+(?: [a-z]+)* '(.*)'$")]
    private static partial System.Text.RegularExpressions.Regex NamedThing();

    // Only sign-ins the same way fold together, so the line's sentence and details hold for every one of them: the
    // action ("signed in" or "signed in with single sign-on") and, for passwords, the method (local or directory).
    private static string Method(AuditEntry entry) =>
        entry.Action + " " + (System.Text.RegularExpressions.Regex.Match(entry.Detail ?? string.Empty, @"\bmethod=(\S+)") is { Success: true } method
            ? method.Groups[1].Value
            : entry.Action.Equals("signin.oidc", StringComparison.OrdinalIgnoreCase) ? entry.Detail : null);

    private static string Day(DateTime time, DateTime now) =>
        DateOnly.FromDateTime(time) == DateOnly.FromDateTime(now) ? " today"
        : DateOnly.FromDateTime(time) == DateOnly.FromDateTime(now).AddDays(-1) ? " yesterday"
        : string.Empty;

    // Successful sign-ins, folded per person and day.
    private static readonly HashSet<string> SignInActions = new(StringComparer.OrdinalIgnoreCase) { "signin.ok", "signin.oidc", Auth.LocalAccount.UsedAction };

    // Checks and previews: they're in the audit log, but they change nothing.
    private static readonly HashSet<string> QuietActions = new(StringComparer.OrdinalIgnoreCase) { "tab.framecheck", "signin.attributes-preview", "mail.test", Homepage.Widgets.Ship.ShipAdmin.TestAction };

    private static string SignInHint(List<string> sso, LdapSettings ldap) =>
        sso.Count > 0 ? $"Single sign-on with {string.Join(", ", sso)}."
        : ldap.UsedForSignIn ? "Passwords are checked against your directory."
        : "HomePort passwords, a directory (LDAP) or single sign-on.";

    private static HealthRow WidgetRow(
        List<string> enabled, bool shown, IReadOnlyDictionary<string, string> prints, WidgetHealth health, HomepageWidgets widgets, DateTime now)
    {
        if (enabled.Count == 0)
        {
            return new("Homepage widgets", "None on", HealthLevel.Neutral, Href: "/admin/homepage", LinkText: "Set up");
        }

        if (!shown)
        {
            return new("Homepage widgets", $"{enabled.Count} on, but nobody can see them", HealthLevel.Warn, "No tab shows the homepage", "/admin/homepage", "Fix");
        }

        var loads = health.Snapshot().Where(load => enabled.Contains(load.Key)).ToList();
        // Only what was found with the settings as they are now.
        var failing = loads.Where(load => load.Value.FailingWith(prints.GetValueOrDefault(load.Key)) == true)
            .Select(load => widgets.Find(load.Key)?.Title ?? load.Key).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var known = loads.Exists(load => load.Value.FailingWith(prints.GetValueOrDefault(load.Key)) is not null);
        var lastGood = loads.Select(load => load.Value.LastSuccess).Max();
        var failures = loads.Sum(load => load.Value.Failures);
        var lastGoodText = lastGood is { } good ? $"Last good load {HumanText.Ago(good, now)}" : "No good load yet";
        var failuresText = failures > 0 ? $" · {HumanText.Count(failures, "failed load")} since HomePort started" : string.Empty;

        return failing.Count > 0
            ? new("Homepage widgets", $"{string.Join(", ", failing)} {(failing.Count == 1 ? "isn't" : "aren't")} loading", HealthLevel.Warn,
                lastGoodText + failuresText, "/admin/homepage", "Check")
            : lastGood is null
                ? new("Homepage widgets", $"{enabled.Count} on", HealthLevel.Neutral, "Not loaded since HomePort started")
                : !known ? new("Homepage widgets", $"{enabled.Count} on", HealthLevel.Neutral, "Not loaded since their settings changed")
                : new("Homepage widgets", $"{enabled.Count} on, loading fine", HealthLevel.Ok, lastGoodText + failuresText);
    }

    private static HealthRow VersionRow(UpdateNotice? update, DateTime now)
    {
        var commit = HomePortVersion.Commit;
        var build = commit == "n/a" ? null : $"Build {commit[..Math.Min(7, commit.Length)]}";
        return update is null
            ? new("Version", HomePortVersion.Text, HealthLevel.Neutral, build, ReleasesUrl, "What's new")
            : new("Version", $"{HomePortVersion.Text}, a newer image is out", HealthLevel.Warn,
                $"{build} · joshlove007/homeport:latest was published {HumanText.Ago(update.Published, now)}. Pull it and recreate the container to update.",
                $"{RepositoryUrl}/compare/{commit}...main", "What's new");
    }

    // With their numbers, to tell them apart.
    private static HealthRow AlikeRow(IReadOnlyList<IReadOnlyList<(int Id, string Username)>> alike) =>
        new("Account names", string.Join("; ", alike.Select(set => string.Join(", ", set.Select(user => $"{user.Username} (user {user.Id})")))), HealthLevel.Warn,
            "The user name, long sign-in name or email of these accounts only differs in how accents are written. They keep working as they are. Change all but one.", "/admin/users", "Users");

    private static HealthRow CredentialsRow(IReadOnlyList<CredentialDue> due) => due.Count switch
    {
        0 => new("Stored credentials", "Nothing due", HealthLevel.Ok,
            $"API tokens show here {CredentialReminders.TokenWarnDays} days before they expire, stored keys and passwords after a year."),
        1 => new("Stored credentials", due[0].Text, HealthLevel.Warn, "Make a new one, enter it in HomePort, then revoke the old one.", due[0].Href, "Renew it"),
        _ => new("Stored credentials", $"{due.Count} due for renewal", HealthLevel.Warn,
            "For each, make a new one, enter it in HomePort, then revoke the old one.") { Items = [.. due.Select(d => (d.Text, d.Href))] },
    };

    // The same line as the Security alerts page's status strip.
    private static HealthRow AlertsRow(SecurityAlertStatus alerts) => alerts.Status switch
    {
        AdminStatus.Ok => new("Security alerts", alerts.Summary, HealthLevel.Ok, alerts.EventsText),
        null => new("Security alerts", alerts.Summary, HealthLevel.Neutral, "Send a test to find out whether it works.", "/admin/security-alerts", "Send a test"),
        AdminStatus.Off => new("Security alerts", alerts.Summary, HealthLevel.Neutral, Href: "/admin/security-alerts", LinkText: "Security alerts"),
        _ => new("Security alerts", alerts.Summary, HealthLevel.Warn, alerts.EventsText, "/admin/security-alerts", alerts.Delivering ? "Check" : "Set up"),
    };

    private static HealthRow? SsoRow(OidcConfig oidc, EntraCertificate entra, DateTime now)
    {
        var expiries = OidcExpiry.All(oidc, entra.Current, now);
        if (expiries.Count == 0)
        {
            return null;
        }

        var soonest = expiries[0];
        var date = soonest.Expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var renew = $"/admin/oidc/{soonest.ProviderId}";
        return soonest.DaysLeft switch
        {
            < 0 => new("Single sign-on", $"The {soonest.What} for {soonest.Name} expired on {date}", HealthLevel.Warn,
                $"Sign-in with {soonest.Name} fails until it's replaced.", renew, "Renew it"),
            <= OidcExpiry.WarnDays => new("Single sign-on", $"The {soonest.What} for {soonest.Name} expires on {date}", HealthLevel.Warn,
                $"In {HumanText.Count(soonest.DaysLeft, "day")}.", renew, "Renew it"),
            _ => new("Single sign-on", "Credentials valid", HealthLevel.Ok, $"Next to expire: {soonest.Name}, {date}"),
        };
    }

    internal static DateTime Started()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime();
    }

    internal static long DatabaseBytes(string path) =>
        new[] { path, path + "-wal" }.Where(File.Exists).Sum(file => new FileInfo(file).Length);

    // Automatic backups that are on but don't happen (a full disk, a folder that can't be written) leave the step open.
    private static (bool Done, string Hint) BackupState(BackupSettings settings, DateTime? saved, DateTime? latest, DateTime now)
    {
        var last = latest is { } made ? HumanText.Ago(made, now) : null;
        if (settings.Interval is not { } interval)
        {
            return last is null ? (false, "Turn on automatic backups, or make one now.")
                : latest >= now - RecentBackup ? (true, $"The last copy was made {last}.")
                : (false, $"The last copy was made {last}. Turn on automatic backups, or make a new one.");
        }

        var schedule = settings.Schedule == BackupSettings.Daily ? "Automatic, every day." : "Automatic, every week.";
        return latest >= now - (2 * interval) ? (true, $"{schedule} The last copy was made {last}.")
            : saved > now - FirstBackup && !ClockAhead.IsAhead(saved.Value, now) ? (true, $"{schedule} The {(last is null ? "first" : "next")} copy is on its way.")
            : (false, $"Automatic backups are on, but {(last is null ? "there's no copy yet" : $"the last copy is from {last}")}. Check Backup & restore.");
    }

    private static string? Shorten(string text) =>
        text.Length == 0 ? null : text.Length <= DetailLength ? text : text[..(DetailLength - 1)].TrimEnd() + "…";
}
