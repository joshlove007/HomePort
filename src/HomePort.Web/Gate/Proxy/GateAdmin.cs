using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>An app as the admin page edits it: lists are text, user names stand for user ids.</summary>
public sealed class GateAppForm
{
    public int? Id { get; set; }
    public string Host { get; set; } = string.Empty;
    public string BackendUrl { get; set; } = string.Empty;
    public bool AllowLocalBackend { get; set; }
    public bool AcceptAnyCertificate { get; set; }
    public GateMode Mode { get; set; } = GateMode.Gate;

    /// <summary>A new app starts open to anyone signed in, as most apps are meant for the household; the form says so.</summary>
    public int MinGroupId { get; set; } = GroupLevels.AnySignedIn;

    /// <summary>User ids (the page shows their names), never names parsed from text.</summary>
    public IReadOnlyCollection<int> AllowedUserIds { get; set; } = [];

    /// <summary>Group ids (levels), chosen from the existing groups.</summary>
    public IReadOnlyCollection<int> AllowedGroupIds { get; set; } = [];

    public string? LanCidrs { get; set; }
    public string? PathPrefixes { get; set; }

    /// <summary>Path rules as edited; copies, so editing never changes a loaded app.</summary>
    public List<GatePathRule> PathRules { get; set; } = [];

    /// <summary>
    /// Header rules as edited; copies too. A stored secret's value is <see cref="SecretStore.Masked"/>
    /// (<see cref="GateHeaderRules.ForForm"/>), which keeps it.
    /// </summary>
    public List<GateHeaderRule> HeaderRules { get; set; } = [];

    /// <summary>Secret header values typed in this form, by their rule's new key; set by the check, stored after the save.</summary>
    internal IReadOnlyDictionary<string, string> NewHeaderSecrets { get; set; } = new Dictionary<string, string>();

    /// <summary>The mode or a path rule lets LAN clients in, so the app's own LAN networks matter (the form shows them).</summary>
    public bool NeedsLanNetworks => Mode is GateMode.Lan or GateMode.LanOnly || PathRules.Any(rule => rule.Access == GatePathAccess.LanOnly);

    public bool PreserveHost { get; set; } = true;
    public bool PassPortalCookies { get; set; }
    public GateCookieForwarding ForwardCookies { get; set; }

    /// <summary>Cookie names, separated by commas, spaces or lines.</summary>
    public string? CookieAllowList { get; set; }

    /// <summary>
    /// On for a new app: HomePort's session cookie stays on its own host, so another host signs people in through the
    /// handshake (without it, a browser would go round between the app and the sign-in page).
    /// </summary>
    public bool HostOnlyCookie { get; set; } = true;

    public GateFraming Framing { get; set; }

    /// <summary>Origins, separated by commas, spaces or lines.</summary>
    public string? ExtraFrameAncestors { get; set; }

    public bool FixHttpRedirects { get; set; }

    /// <summary><see cref="GatedApp.ShowOnStartPage"/>; an app made for a tab already shows as that tab.</summary>
    public bool ShowOnStartPage { get; set; }

    public bool SendIdentityHeaders { get; set; } = true;

    /// <summary>The HomePort bar is on; <see cref="BarStyle"/> says how it looks. <see cref="Bar"/> is both as one choice.</summary>
    public bool InjectBar { get; set; }

    public GateBarStyle BarStyle { get; set; }

    /// <summary>The top bar pushes the page down (on by default); stored inverted, as <see cref="GatedApp.BarOverlapsPage"/>.</summary>
    public bool BarPushDown { get; set; } = true;

    /// <summary>Off, the pill or the top bar: the editor's one choice for <see cref="InjectBar"/> and <see cref="BarStyle"/>.</summary>
    public GateBarChoice Bar
    {
        get => !InjectBar ? GateBarChoice.Off : BarStyle == GateBarStyle.TopBar ? GateBarChoice.TopBar : GateBarChoice.Pill;
        set
        {
            InjectBar = value != GateBarChoice.Off;
            // Off keeps the style, so turning the bar back on brings back the one chosen before.
            if (value != GateBarChoice.Off)
            {
                BarStyle = value == GateBarChoice.TopBar ? GateBarStyle.TopBar : GateBarStyle.Pill;
            }
        }
    }

    /// <summary>Seconds the app may stay idle before the gate gives up (<see cref="GatedApp.ActivityTimeoutSeconds"/>).</summary>
    public int ActivityTimeoutSeconds { get; set; } = GateRules.DefaultActivityTimeoutSeconds;

    /// <summary>Seconds connecting may take; null for the gate's default.</summary>
    public int? ConnectTimeoutSeconds { get; set; }

    /// <summary>The upload limit in MB; null for none.</summary>
    public int? MaxRequestBodyMegabytes { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>The tab the app was made for (shown, never changed here).</summary>
    public int? TabId { get; set; }

    /// <summary>Path mode: the app's prefix on HomePort's host (shown, never changed here).</summary>
    public string? PathPrefix { get; set; }

    public bool Maintenance { get; set; }
    public string? MaintenanceMessage { get; set; }
}

/// <summary>The HomePort bar setting as the gate editor offers it.</summary>
public enum GateBarChoice
{
    Off,
    Pill,
    TopBar,
}

/// <summary>
/// The changes Admin > Gate makes. Each runs inside <see cref="Components.Admin.AdminPage.ChangeAsync"/> (one transaction,
/// caller re-read) and only for full Admins: the gate decides who reaches other apps. Callers reload
/// <see cref="GateConfig"/> after a successful change.
/// </summary>
internal static partial class GateAdmin
{
    public const int MaxFrameAncestors = 20;

    /// <summary>
    /// Whether the gate runs, and the LAN networks. <paramref name="confirm"/> runs when a network is added: everyone on it
    /// gets in without signing in.
    /// </summary>
    public static async Task<AdminError?> SaveSettingsAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, bool proxyEnabled, string? lanText,
        Func<CancellationToken, Task<AdminError?>> confirm, AdminCall? call = null)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminError.NotAuthorized;
        }

        if (proxyEnabled && string.IsNullOrWhiteSpace(options.PublicUrl))
        {
            return Invalid("Set HomePort__PublicUrl first: the gate sends people to HomePort's sign-in page there.");
        }

        var lan = GateRules.SplitList(lanText);
        if (GateRules.ParseNetworks(lan).Invalid is { } invalid)
        {
            return Invalid($"Not a LAN network: {invalid}");
        }

        var settings = new SettingsStore(db, time);
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
        if (GateRules.TooWideError(lan, gate.LanNetworks) is { } tooWide)
        {
            return Invalid(tooWide);
        }

        if (GateRules.AddsNetworks(lan, gate.LanNetworks) && await confirm(CancellationToken.None) is { } unconfirmed)
        {
            return unconfirmed;
        }

        gate.ProxyEnabled = proxyEnabled;
        gate.LanNetworks = lan;
        var detail = $"Built-in gate {(proxyEnabled ? "on" : "off")}, {lan.Count} LAN network(s)";
        if (call is null)
        {
            AdminAudit.Add(db, caller, time, "gate.proxy", detail);
        }
        else
        {
            AdminAudit.Add(call, "gate.proxy", detail);
        }
        await settings.SaveAsync(GateSettings.Section, gate);
        return null;
    }

    /// <summary>
    /// The app addresses settings (docs/gate.md "HomePort bar and app addresses"): the app domain (empty: HomePort's own
    /// host) and the bar style new apps from tabs start with.
    /// </summary>
    public static async Task<AdminError?> SaveAppAddressSettingsAsync(HomePortDb db, CurrentUser caller, TimeProvider time, string? appDomain, GateBarStyle barStyle)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminError.NotAuthorized;
        }

        var domain = string.IsNullOrWhiteSpace(appDomain) ? null : GateSettings.NormalizeHostName(appDomain);
        if (domain is not null && (!GateSettings.IsValid(domain) || domain.StartsWith('*') || domain.StartsWith('.') || !domain.Contains('.', StringComparison.Ordinal)))
        {
            return Invalid("The app domain must be a domain name like homeport.example.com (apps get names under it).");
        }

        var settings = new SettingsStore(db, time);
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
        gate.AppDomain = domain;
        gate.BarStyle = Enum.IsDefined(barStyle) ? barStyle : GateBarStyle.Pill;
        AdminAudit.Add(db, caller, time, "gate.addresses", $"App domain {domain ?? "(HomePort's host)"}, new apps get the {(gate.BarStyle == GateBarStyle.TopBar ? "top bar" : "pill")}");
        await settings.SaveAsync(GateSettings.Section, gate);
        return null;
    }

    /// <summary>
    /// Which port the apps are reached on (<see cref="GateSettings.AppPort"/>). The addresses of the tabs whose apps move along with
    /// it are changed too. <paramref name="confirm"/> runs when that port becomes another: sign-ins go there from then on.
    /// </summary>
    public static async Task<AdminError?> SaveAppPortAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, GateAppPort port, Func<CancellationToken, Task<AdminError?>> confirm, AdminCall? call = null)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminError.NotAuthorized;
        }

        var settings = new SettingsStore(db, time);
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
        if (gate.AppPort == port)
        {
            return null;
        }

        var moves = PortMoves(gate, port, options);
        if (moves && await confirm(CancellationToken.None) is { } unconfirmed)
        {
            return unconfirmed;
        }

        var tabs = await SetAppPortAsync(db, settings, gate, port, options);
        var detail = $"Apps are reached on {PortWords(port)}{(tabs == 0 ? string.Empty : $", {tabs} tab address(es) changed")}";
        if (call is null)
        {
            AdminAudit.Add(db, caller, time, "gate.addresses", detail);
        }
        else
        {
            AdminAudit.Add(call, "gate.addresses", detail);
        }

        await db.SaveChangesAsync();
        return null;
    }

    internal static string PortWords(GateAppPort port) => port == GateAppPort.Standard ? "the standard port" : "HomePort's own port";

    /// <summary>Whether choosing <paramref name="port"/> gives the apps another port than they have.</summary>
    internal static bool PortMoves(GateSettings gate, GateAppPort port, HomePortOptions options) =>
        Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) && gate.AppsAt(portal).Port != GateSettings.AppsAt(portal, port).Port;

    /// <summary>Saves the port and moves the addresses of the tabs made for an app (<see cref="GatedApp.TabId"/>); returns how many changed.</summary>
    internal static async Task<int> SetAppPortAsync(HomePortDb db, SettingsStore settings, GateSettings gate, GateAppPort port, HomePortOptions options)
    {
        var changed = 0;
        if (PortMoves(gate, port, options))
        {
            var portal = new Uri(options.PublicUrl!);
            var linked = await db.GatedApps.AsNoTracking().Where(a => a.TabId != null && a.PathPrefix == null).Select(a => new { a.Host, a.TabId }).ToListAsync();
            foreach (var app in linked)
            {
                var (old, next) = (AppAddresses.HostAddress(gate.AppsAt(portal), app.Host), AppAddresses.HostAddress(GateSettings.AppsAt(portal, port), app.Host));
                if (await db.Tabs.FindAsync(app.TabId) is { Url: { } url } tab && url.StartsWith(old, StringComparison.OrdinalIgnoreCase))
                {
                    tab.Url = next + url[old.Length..];
                    changed++;
                }
            }
        }

        gate.AppPort = port;
        await settings.SaveAsync(GateSettings.Section, gate);
        return changed;
    }

    /// <summary>Keeps what a wildcard test found (<see cref="WildcardProbe"/>), for the editors and the gate page.</summary>
    public static async Task<AdminError?> SaveWildcardCheckAsync(HomePortDb db, CurrentUser caller, TimeProvider time, WildcardCheck check)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminError.NotAuthorized;
        }

        var settings = new SettingsStore(db, time);
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
        gate.Wildcard = check;
        AdminAudit.Add(db, caller, time, "gate.wildcard", $"Wildcard test for {check.Domain}: {(check.Works ? "works" : "not working")}");
        await settings.SaveAsync(GateSettings.Section, gate);
        return null;
    }

    public static async Task<AdminError?> SaveAppAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, GateAppForm form,
        Func<ConfirmGroup, CancellationToken, Task<AdminError?>> confirm, SecretStore? secrets = null)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminError.NotAuthorized;
        }

        var (app, changed, error) = await StageAppAsync(db, time, options, form);
        if (error is not null)
        {
            return error;
        }

        var opening = Opening(db, app!);
        if (await ConfirmAsync(db, app!, confirm, CancellationToken.None) is { } unconfirmed)
        {
            return unconfirmed;
        }

        await db.SaveChangesAsync();
        await GateHeaderRules.SaveSecretsAsync(secrets, form.NewHeaderSecrets);
        AdminAudit.Add(db, caller, time, changed is null ? "gate.app.create" : "gate.app.update", AdminAudit.Describe("Gated app", app!.Id, app.Host, changed));
        foreach (var (action, detail) in opening?.Entries ?? [])
        {
            AdminAudit.Add(db, caller, time, action, detail(app));
        }

        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>
    /// Has the person confirm it's them for each group that saving the tracked <paramref name="app"/> asks for
    /// (<see cref="Asks"/>): null when it may be saved. A plan's step isn't asked; its <paramref name="notes"/>
    /// (<see cref="AdminCall.LoosenedNotes"/>) get what the approval asks with.
    /// </summary>
    internal static async Task<AdminError?> ConfirmAsync(
        HomePortDb db, GatedApp app, Func<ConfirmGroup, CancellationToken, Task<AdminError?>> confirm, CancellationToken cancellationToken, List<GateLoosened>? notes = null)
    {
        var lan = await LanAsync(db, cancellationToken);
        var loosened = Loosened(db, app, lan, lan);
        if (loosened is not null)
        {
            notes?.Add(loosened);
        }

        return await ConfirmAsync(Asks(db, app, loosened), loosened?.Words, confirm, cancellationToken);
    }

    /// <summary>
    /// The same for <paramref name="groups"/>. The first one that's asked says <paramref name="why"/>, whichever it is: one
    /// answer does for the others, so nobody would read it there.
    /// </summary>
    internal static async Task<AdminError?> ConfirmAsync(
        IEnumerable<ConfirmGroup> groups, string? why, Func<ConfirmGroup, CancellationToken, Task<AdminError?>> confirm, CancellationToken cancellationToken)
    {
        foreach (var group in groups)
        {
            if (await confirm(group, cancellationToken) is { } unconfirmed)
            {
                unconfirmed.Ask?.Why = why;
                return unconfirmed;
            }
        }

        return null;
    }

    /// <summary>The gate's own LAN networks as they're saved now, for apps without a list of their own.</summary>
    internal static async Task<IReadOnlyList<IPNetwork>> LanAsync(HomePortDb db, CancellationToken cancellationToken) =>
        GateRules.ParseNetworks((await new SettingsStore(db, TimeProvider.System).GetAsync<GateSettings>(GateSettings.Section, cancellationToken)).LanNetworks?.OfType<string>() ?? []).Networks;

    /// <summary>
    /// What saving the tracked <paramref name="app"/> has a person confirm, when it makes it less strict as
    /// <paramref name="loosened"/> says (<see cref="Loosened"/>). Making it stricter, and what changes nothing about it, doesn't ask.
    /// </summary>
    internal static IEnumerable<ConfirmGroup> Asks(HomePortDb db, GatedApp app, GateLoosened? loosened)
    {
        if (NeedsProof(db, app))
        {
            yield return ConfirmGroup.Addresses;
        }

        if (loosened is not null)
        {
            yield return ConfirmGroup.AppAccess;
        }
    }

    /// <summary>What saving the tracked <paramref name="app"/> makes less strict (<see cref="GateReach.Loosened"/>), or null. Call it before the save.</summary>
    internal static GateLoosened? Loosened(HomePortDb db, GatedApp app, IReadOnlyList<IPNetwork> lanBefore, IReadOnlyList<IPNetwork> lanAfter) =>
        GateReach.Loosened(Before(db, app), app, lanBefore, lanAfter);

    /// <summary>
    /// Whether a person confirms it's them before the tracked <paramref name="app"/> is saved: a new app, one that people
    /// reach at or that leads to another address (they may type that app's password there), or one that gets more of the
    /// visitors' cookies, learns who they are or stops checking the server's certificate. Every change to its header rules
    /// asks too, their order included. How it looks and turning things off
    /// don't ask; making it less strict is asked for on its own (<see cref="Asks"/>).
    /// </summary>
    internal static bool NeedsProof(HomePortDb db, GatedApp app)
    {
        var entry = db.Entry(app);
        return entry.State == EntityState.Added ||
            entry.Property(a => a.BackendUrl).OriginalValue.TrimEnd('/') != app.BackendUrl.TrimEnd('/') ||
            entry.Property(a => a.Host).IsModified || entry.Property(a => a.PathPrefix).IsModified ||
            TurnedOn(a => a.PassPortalCookies) || TurnedOn(a => a.SendIdentityHeaders) || TurnedOn(a => a.AcceptAnyCertificate) ||
            (app.ForwardCookies == GateCookieForwarding.All
                ? entry.Property(a => a.ForwardCookies).OriginalValue != GateCookieForwarding.All
                : app.CookieAllowList.Except(entry.Property(a => a.CookieAllowList).OriginalValue ?? [], StringComparer.Ordinal).Any() &&
                    entry.Property(a => a.ForwardCookies).OriginalValue != GateCookieForwarding.All) ||
            (entry.ComplexCollection(a => a.HeaderRules).IsModified &&
                !GateHeaderRules.Same(((GatedApp)entry.OriginalValues.ToObject()).HeaderRules, app.HeaderRules));

        bool TurnedOn(System.Linq.Expressions.Expression<Func<GatedApp, bool>> setting) =>
            entry.Property(setting) is { CurrentValue: true, OriginalValue: false };
    }

    /// <summary>
    /// Written next to an app's <c>gate.app.create</c> or <c>gate.app.update</c> entry when that save made it public; the
    /// security alerts raise "An app was made public" from it (<c>AuditAlerts</c>).
    /// </summary>
    public const string PublicAction = "gate.app.public";

    /// <summary>
    /// Written instead of <see cref="PublicAction"/> when a save made some paths of an app that isn't public public (path
    /// rules); the security alerts raise "A path on … was made public" from it.
    /// </summary>
    public const string PublicPathsAction = "gate.app.public-paths";

    /// <summary>
    /// Written instead of <see cref="PublicPathsAction"/> when it can't be told whether paths opened, since names differ
    /// only in capitals or have letters whose capitals aren't plain; the security alerts raise "… may now open without signing in" from it.
    /// </summary>
    public const string MaybePublicPathsAction = "gate.app.maybe-public-paths";

    /// <summary>Written when a changed rule or path opens something on the LAN only. It raises no alert.</summary>
    public const string LanPathsAction = "gate.app.lan-paths";

    /// <summary>
    /// Whether an app in <paramref name="mode"/> lets anyone open its front page without signing in to HomePort: No
    /// sign-in mode, or sign-in on some paths unless one of them is <c>/</c> (which covers every path).
    /// </summary>
    public static bool IsPublic(GateMode mode, IReadOnlyCollection<string> pathPrefixes) =>
        mode == GateMode.Open || (mode == GateMode.Paths && !pathPrefixes.Contains("/"));

    /// <summary>
    /// What saving the tracked <paramref name="app"/> opens without signing in that wasn't open before
    /// (<see cref="GateReach"/>), or null. The question before the save and the entries after it both come from this, so
    /// call it once, before the save.
    /// </summary>
    internal static GateOpening? Opening(HomePortDb db, GatedApp app)
    {
        var before = Before(db, app);
        var reached = GateReach.Compare(before, app);
        if (!reached.Asks)
        {
            return null;
        }

        if (reached.Everything && IsPublic(app.Mode, app.PathPrefixes))
        {
            return new GateOpening([(PublicAction, PublicDetail)]);
        }

        var entries = new List<(string Action, Func<GatedApp, string> Detail)>();
        // What's sure and what isn't go in one entry, and so in one alert.
        string[] may = [.. reached.MayOpen.Except(reached.Anyone, StringComparer.OrdinalIgnoreCase)];
        if (reached.Anyone.Count > 0)
        {
            entries.Add((PublicPathsAction, saved => PathsDetail(saved, reached.Anyone, MadePublic) + AndMaybe(may, MayOpen)));
        }
        else if (may.Length > 0)
        {
            entries.Add((MaybePublicPathsAction, saved => PathsDetail(saved, may, MayOpen)));
        }

        // A new app, one that's turned on or another mode says so in the save's own entry.
        if (before is not null && before.Mode == app.Mode && (before.Enabled || !app.Enabled))
        {
            // What may have opened to anyone is named above already.
            string[] mayOnLan = [.. reached.MayOpenOnLan.Except([.. reached.Anyone, .. reached.MayOpen, .. reached.Lan], StringComparer.OrdinalIgnoreCase)];
            if (reached.Lan.Count > 0)
            {
                entries.Add((LanPathsAction, saved => PathsDetail(saved, reached.Lan, OpenOnLan) + AndMaybe(mayOnLan, MayOpenOnLan)));
            }
            else if (mayOnLan.Length > 0)
            {
                entries.Add((LanPathsAction, saved => PathsDetail(saved, mayOnLan, MayOpenOnLan)));
            }
        }

        return new GateOpening(entries);
    }

    private static GatedApp? Before(HomePortDb db, GatedApp app) =>
        db.Entry(app) is { State: not EntityState.Added } entry ? (GatedApp)entry.OriginalValues.ToObject() : null;

    /// <summary>The <see cref="PublicAction"/> entry's detail: the app by id and address (the alert reads the address).</summary>
    internal static string PublicDetail(GatedApp app) =>
        AdminAudit.Describe("Gated app", app.Id, app.Host + app.PathPrefix) + ": anyone who finds it can reach it without signing in to HomePort";

    // What PathsDetail says about the paths, and ReadPaths reads.
    internal const string MadePublic = "made public, open without signing in to HomePort";
    internal const string MayOpen = "may now open without signing in to HomePort";
    private const string OpenOnLan = "now open on the LAN without signing in to HomePort";
    private const string MayOpenOnLan = "may now open on the LAN without signing in to HomePort";

    /// <summary>
    /// A <see cref="PublicPathsAction"/>, <see cref="MaybePublicPathsAction"/> or <see cref="LanPathsAction"/> entry's
    /// detail: the app by id and address, how many paths, what happened to them and up to three of them, so a long list
    /// can't be cut short in the log. A path that looks like it holds a secret (a webhook token) is only counted, never
    /// written.
    /// </summary>
    internal static string PathsDetail(GatedApp app, IReadOnlyList<string> paths, string happened) =>
        AdminAudit.Describe("Gated app", app.Id, app.Host + app.PathPrefix) + ": " + Listed(paths, happened);

    /// <summary>After <see cref="PathsDetail"/>: the paths it can't be told of, or nothing.</summary>
    internal static string AndMaybe(IReadOnlyList<string> paths, string happened) => paths.Count == 0 ? string.Empty : "; " + Listed(paths, happened);

    private static string Listed(IReadOnlyList<string> paths, string happened)
    {
        List<string> shown = [.. paths.Where(path => !AuditRedaction.LooksSecret(path)).Take(3).Select(Quoted)];
        var rest = paths.Count - shown.Count;
        var list = shown.Count == 0 ? string.Empty : ": " + string.Join(", ", shown) + (rest > 0 ? $" and {rest} more" : string.Empty);
        return string.Create(CultureInfo.InvariantCulture, $"{paths.Count} {(paths.Count == 1 ? "path" : "paths")} {happened}{list}");
    }

    // A path with anything but letters, digits and ._~-/ in it (a space, a comma) is quoted, with a backslash before a quote
    // or a backslash inside it, so nothing in it reads as the list's own words (ReadPaths).
    private static string Quoted(string path)
    {
        if (path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '~' or '-'))
        {
            return path;
        }

        var quoted = new StringBuilder("\"");
        foreach (var c in path)
        {
            _ = c is '"' or '\\' ? quoted.Append('\\').Append(c)
                : char.IsControl(c) ? quoted.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}")
                : quoted.Append(c);
        }

        return quoted.Append('"').ToString();
    }

    /// <summary>
    /// Reads what <see cref="PathsDetail"/> and <see cref="AndMaybe"/> wrote, for the security alerts. Null when it can't
    /// read all of it, as with an entry that was cut short: then there may be more in it.
    /// </summary>
    internal static (GateListed First, GateListed? Maybe)? ReadPaths(string? detail)
    {
        if (detail is null || WrittenPaths().Match(detail) is not { Success: true } match)
        {
            return null;
        }

        return (Read("n", "path"), match.Groups["n2"].Success ? Read("n2", "path2") : null);

        GateListed Read(string count, string path) => new(int.Parse(match.Groups[count].Value, CultureInfo.InvariantCulture), [.. match.Groups[path].Captures.Select(capture => Unquoted(capture.Value))]);

        static string Unquoted(string path) => path[0] != '"' ? path
            : Escaped().Replace(path[1..^1], m => m.Groups[1].Success ? ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString() : m.Value[1..]);
    }

    private const string WrittenPath = @"/[A-Za-z0-9._~/-]*|""(?:[^""\\]|\\.)*""";

    [GeneratedRegex(@"\A[^']*'[^']*': (?<n>[0-9]{1,6}) paths? (?:" + MadePublic + "|" + MayOpen + "|" + OpenOnLan + "|" + MayOpenOnLan + @")(?:: (?<path>" + WrittenPath + @")(?:, (?<path>" + WrittenPath + @")){0,2}(?: and [0-9]{1,6} more)?)?" +
        @"(?:; (?<n2>[0-9]{1,6}) paths? (?:" + MayOpen + "|" + MayOpenOnLan + @")(?:: (?<path2>" + WrittenPath + @")(?:, (?<path2>" + WrittenPath + @")){0,2}(?: and [0-9]{1,6} more)?)?)?(?:; asked for by token '.*)?\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex WrittenPaths();

    [GeneratedRegex(@"\\(?:u([0-9a-f]{4})|.)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Escaped();

    /// <summary>
    /// Checks <paramref name="form"/> and puts it on a tracked app (new or existing) without saving. Returns the app and
    /// the names of the changed fields (null for a new app), or the error.
    /// </summary>
    internal static async Task<(GatedApp? App, List<string>? Changed, AdminError? Error)> StageAppAsync(HomePortDb db, TimeProvider time, HomePortOptions options, GateAppForm form)
    {
        var (app, error) = await CheckAsync(db, time, options, form);
        if (error is not null)
        {
            return (null, null, error);
        }

        var entry = db.Entry(app!);
        if (entry.State == EntityState.Added)
        {
            return (app, null, null);
        }

        var changed = entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name is nameof(GatedApp.Framing) or nameof(GatedApp.ForwardCookies) or nameof(GatedApp.Mode) or nameof(GatedApp.BarStyle)
                or nameof(GatedApp.ActivityTimeoutSeconds) or nameof(GatedApp.ConnectTimeoutSeconds) or nameof(GatedApp.MaxRequestBodyMegabytes)
            ? $"{p.Metadata.Name} ({p.OriginalValue} -> {p.CurrentValue})"
            : p.Metadata.Name).ToList();
        if (entry.ComplexCollection(a => a.PathRules).IsModified)
        {
            changed.Add(nameof(GatedApp.PathRules));
        }

        if (entry.ComplexCollection(a => a.HeaderRules).IsModified)
        {
            changed.Add(nameof(GatedApp.HeaderRules));
        }

        return (app, changed, null);
    }

    private static async Task<(GatedApp? App, AdminError? Error)> CheckAsync(HomePortDb db, TimeProvider time, HomePortOptions options, GateAppForm form)
    {
        // A path-mode app (made from a tab) keeps HomePort's host and its prefix whatever the form says.
        var pathApp = form.Id is { } editedId ? await db.GatedApps.AsNoTracking().Where(a => a.Id == editedId && a.PathPrefix != null).Select(a => a.Host).FirstOrDefaultAsync() : null;
        var host = pathApp ?? GateRules.NormalizeAppHost(form.Host);
        if (host is null)
        {
            return Fail("The host must be a host name like sonarr.example.com.");
        }

        var portalHost = Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) ? GateSettings.NormalizeHostName(portal.HostName()) : null;
        if (host == portalHost && pathApp is null)
        {
            return Fail("That is HomePort's own host; it can't be gated.");
        }

        var (backend, backendError) = GateRules.CheckBackend(form.BackendUrl, form.AllowLocalBackend);
        if (backend is null)
        {
            return Fail(backendError!);
        }

        var backendHost = GateSettings.NormalizeHostName(backend.HostName());
        if (backendHost == host || backendHost == portalHost)
        {
            return Fail("The backend can't be the gated host or HomePort itself.");
        }

        if (!Enum.IsDefined(form.Mode))
        {
            return Fail("Choose how people sign in.");
        }

        if (form.MinGroupId is < GroupLevels.Admin or > GroupLevels.AnySignedIn)
        {
            return Fail("The group must be 0 to 998 (998 is anyone signed in).");
        }

        if (await ExistingIdsAsync(form.AllowedUserIds, db.Users.Select(u => u.Id)) is not { } users)
        {
            return Fail($"Allowed users must be existing users, at most {GateRules.MaxAllowed}.");
        }

        if (await ExistingIdsAsync(form.AllowedGroupIds, db.Groups.Select(g => g.Id)) is not { } groups)
        {
            return Fail($"Allowed groups must be existing groups, at most {GateRules.MaxAllowed}.");
        }

        var lan = GateRules.SplitList(form.LanCidrs);
        if (GateRules.ParseNetworks(lan).Invalid is { } badNetwork)
        {
            return Fail($"Not a LAN network: {badNetwork}");
        }

        var savedLan = form.Id is { } lanAppId ? await db.GatedApps.AsNoTracking().Where(a => a.Id == lanAppId).Select(a => a.LanCidrs).FirstOrDefaultAsync() : null;
        if (GateRules.TooWideError(lan, savedLan ?? []) is { } tooWide)
        {
            return Fail(tooWide);
        }

        var (prefixes, badPrefix) = GateRules.ParsePathPrefixes(form.PathPrefixes);
        if (badPrefix is not null)
        {
            return Fail($"Not a path prefix: {badPrefix}");
        }

        if (form.Mode == GateMode.Paths && prefixes.Count == 0)
        {
            return Fail("\"Sign-in only on some paths\" needs at least one path, such as /admin.");
        }

        var (rules, badRule) = GatePathRules.Parse(form.PathRules);
        if (badRule is not null)
        {
            return Fail($"Path rule: {badRule}");
        }

        // A LAN-only app or path with no LAN networks anywhere would refuse everyone.
        if ((form.Mode == GateMode.LanOnly || rules.Any(r => r.Access == GatePathAccess.LanOnly)) && lan.Count == 0 &&
            (await new SettingsStore(db, time).GetAsync<GateSettings>(GateSettings.Section)).LanNetworks.Count == 0)
        {
            return Fail((form.Mode == GateMode.LanOnly ? $"\"{GateSummary.ModeLabel(GateMode.LanOnly)}\"" : "A \"LAN only\" path rule") + " needs LAN networks: list them for this app, or under the gate's LAN networks first.");
        }

        var (ancestors, badAncestor) = ParseFrameAncestors(form.ExtraFrameAncestors);
        if (badAncestor is not null)
        {
            return Fail($"Not a site address: {badAncestor}. Use an origin like https://dash.example.com, at most {MaxFrameAncestors}.");
        }

        var (cookieNames, badCookie) = GateCookiePolicy.Parse(form.CookieAllowList);
        if (badCookie is not null)
        {
            return Fail(badCookie);
        }

        if (!GateRules.IsActivityTimeout(form.ActivityTimeoutSeconds))
        {
            return Fail($"The idle timeout must be {GateRules.MinActivityTimeoutSeconds} to {GateRules.MaxActivityTimeoutSeconds} seconds (a day).");
        }

        if (form.ConnectTimeoutSeconds is { } connect && !GateRules.IsConnectTimeout(connect))
        {
            return Fail($"The connect timeout must be {GateRules.MinConnectTimeoutSeconds} to {GateRules.MaxConnectTimeoutSeconds} seconds (empty for {GateRules.DefaultConnectTimeoutSeconds}).");
        }

        if (form.MaxRequestBodyMegabytes is { } megabytes && !GateRules.IsBodyLimit(megabytes))
        {
            return Fail($"The upload limit must be 1 to {GateRules.MaxRequestBodyMegabytes} MB (empty for no limit).");
        }

        var message = form.MaintenanceMessage?.Trim();
        if (message?.Length > 500)
        {
            return Fail("The maintenance message is longer than 500 characters.");
        }

        if (pathApp is null && await db.GatedApps.AnyAsync(a => a.Host == host && a.PathPrefix == null && a.Id != (form.Id ?? 0)))
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, $"{host} is already gated."));
        }

        var saved = form.Id is { } savedId ? await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == savedId) : null;
        var moved = saved is not null && GateHeaderRules.Moved(saved.BackendUrl, saved.AcceptAnyCertificate, backend.AbsoluteUri, form.AcceptAnyCertificate);
        var (headers, newSecrets, badHeader) = GateHeaderRules.Parse(form.HeaderRules, saved?.HeaderRules ?? [], moved);
        if (badHeader is not null)
        {
            return Fail($"Header rule: {badHeader}");
        }

        GatedApp app;
        if (form.Id is { } id)
        {
            if (await db.GatedApps.FindAsync(id) is not { } existing)
            {
                return (null, new AdminError(StatusCodes.Status404NotFound, "That app no longer exists."));
            }

            app = existing;
        }
        else if (await db.GatedApps.CountAsync() >= GateRules.MaxApps)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, $"The gate holds at most {GateRules.MaxApps} apps."));
        }
        else
        {
            app = new GatedApp { Host = host, BackendUrl = backend.AbsoluteUri };
            db.GatedApps.Add(app);
        }

        form.NewHeaderSecrets = newSecrets;
        if (!GateHeaderRules.Same(app.HeaderRules, headers))
        {
            await GateHeaderRules.DropSecretsAsync(db, app.HeaderRules, headers);
            app.HeaderRules = headers;
        }

        app.Host = host;
        app.BackendUrl = backend.AbsoluteUri;
        app.AllowLocalBackend = form.AllowLocalBackend;
        app.AcceptAnyCertificate = form.AcceptAnyCertificate;
        app.Mode = form.Mode;
        // An app made for a tab lets in the tab's group (AppAddresses keeps them equal): only the tab editor changes it.
        if (app.TabId is null)
        {
            app.MinGroupId = form.MinGroupId;
        }

        app.AllowedUserIds = users;
        app.AllowedGroupIds = groups;
        app.LanCidrs = lan;
        app.PathPrefixes = prefixes;
        if (!SameRules(app.PathRules, rules))
        {
            app.PathRules = rules;
        }

        app.PreserveHost = form.PreserveHost;
        app.PassPortalCookies = form.PassPortalCookies;
        app.ForwardCookies = Enum.IsDefined(form.ForwardCookies) ? form.ForwardCookies : GateCookieForwarding.All;
        app.CookieAllowList = cookieNames;
        // Path-mode apps share HomePort's host, where the handshake has nowhere to land.
        app.HostOnlyCookie = form.HostOnlyCookie && app.PathPrefix is null;
        app.Framing = Enum.IsDefined(form.Framing) ? form.Framing : GateFraming.OnlyHomePort;
        app.ExtraFrameAncestors = ancestors;
        app.FixHttpRedirects = form.FixHttpRedirects;
        app.ShowOnStartPage = form.ShowOnStartPage && app.TabId is null;
        app.SendIdentityHeaders = form.SendIdentityHeaders;
        app.InjectBar = form.InjectBar;
        app.BarStyle = Enum.IsDefined(form.BarStyle) ? form.BarStyle : GateBarStyle.Pill;
        app.BarOverlapsPage = !form.BarPushDown;
        app.ActivityTimeoutSeconds = form.ActivityTimeoutSeconds;
        app.ConnectTimeoutSeconds = form.ConnectTimeoutSeconds;
        app.MaxRequestBodyMegabytes = form.MaxRequestBodyMegabytes;
        app.Enabled = form.Enabled;
        app.Maintenance = form.Maintenance;
        app.MaintenanceMessage = string.IsNullOrEmpty(message) ? null : message;
        return (app, null);

        static (GatedApp?, AdminError?) Fail(string message) => (null, Invalid(message));
    }

    private static bool SameRules(List<GatePathRule> stored, List<GatePathRule> wanted) =>
        stored.Count == wanted.Count &&
        stored.Zip(wanted).All(pair => pair.First.Prefix == pair.Second.Prefix && pair.First.Access == pair.Second.Access && pair.First.MinGroupId == pair.Second.MinGroupId);

    /// <summary>
    /// Deletes app <paramref name="id"/>, as the gate page and (with <paramref name="call"/>, whose Via the audit entries
    /// get) the admin API and plans do. An app made for a tab gives the tab its own address back, in a new window.
    /// </summary>
    public static async Task<AdminError?> DeleteAppAsync(HomePortDb db, CurrentUser caller, TimeProvider time, int id, AdminCall? call = null)
    {
        void Audit(string action, string detail)
        {
            if (call is null)
            {
                AdminAudit.Add(db, caller, time, action, detail);
            }
            else
            {
                AdminAudit.Add(call, action, detail);
            }
        }

        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminError.NotAuthorized;
        }

        if (await db.GatedApps.FindAsync(id) is not { } app)
        {
            return null;
        }

        await GateHeaderRules.DropSecretsAsync(db, app.HeaderRules, []);
        db.GatedApps.Remove(app);
        await db.GateHandshakeCodes.Where(c => c.AppId == id).ExecuteDeleteAsync();
        // An app made for a tab: the tab opens the app's own address again, in a new window, rather than one that's gone.
        if (app.TabId is { } tabId && await db.Tabs.FindAsync(tabId) is { } tab && AppAddresses.PointsAt(tab.Url, app))
        {
            tab.Url = app.BackendUrl;
            tab.SameWindow = false;
            Audit("tab.update", AdminAudit.Describe("Tab", tab.Id, tab.Name, ["Url", "SameWindow"]));
        }

        Audit("gate.app.delete", AdminAudit.Describe("Gated app", app.Id, app.Host + app.PathPrefix));
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>
    /// Turns a stored app back into the form. Ids of users or groups deleted since are left out (they can't be chosen
    /// again, and leaving them out only narrows access).
    /// </summary>
    public static GateAppForm ToForm(GatedApp app, IReadOnlySet<int> userIds, IReadOnlySet<int> groupIds) => new()
    {
        Id = app.Id,
        Host = app.Host,
        BackendUrl = app.BackendUrl,
        AllowLocalBackend = app.AllowLocalBackend,
        AcceptAnyCertificate = app.AcceptAnyCertificate,
        Mode = app.Mode,
        MinGroupId = app.MinGroupId,
        AllowedUserIds = [.. app.AllowedUserIds.Where(userIds.Contains)],
        AllowedGroupIds = [.. app.AllowedGroupIds.Where(groupIds.Contains)],
        LanCidrs = string.Join(", ", app.LanCidrs),
        PathPrefixes = string.Join(", ", app.PathPrefixes),
        PathRules = [.. app.PathRules.Select(rule => new GatePathRule { Prefix = rule.Prefix, Access = rule.Access, MinGroupId = rule.MinGroupId })],
        HeaderRules = GateHeaderRules.ForForm(app.HeaderRules),
        PreserveHost = app.PreserveHost,
        PassPortalCookies = app.PassPortalCookies,
        ForwardCookies = app.ForwardCookies,
        CookieAllowList = string.Join(", ", app.CookieAllowList),
        HostOnlyCookie = app.HostOnlyCookie,
        Framing = app.Framing,
        ExtraFrameAncestors = string.Join(", ", app.ExtraFrameAncestors),
        FixHttpRedirects = app.FixHttpRedirects,
        ShowOnStartPage = app.ShowOnStartPage,
        SendIdentityHeaders = app.SendIdentityHeaders,
        InjectBar = app.InjectBar,
        BarStyle = Enum.IsDefined(app.BarStyle) ? app.BarStyle : GateBarStyle.Pill,
        BarPushDown = !app.BarOverlapsPage,
        // A row from before the setting existed reads 0: the gate uses the default for it, and so does the form.
        ActivityTimeoutSeconds = GateRules.IsActivityTimeout(app.ActivityTimeoutSeconds) ? app.ActivityTimeoutSeconds : GateRules.DefaultActivityTimeoutSeconds,
        ConnectTimeoutSeconds = app.ConnectTimeoutSeconds,
        MaxRequestBodyMegabytes = app.MaxRequestBodyMegabytes,
        Enabled = app.Enabled,
        TabId = app.TabId,
        PathPrefix = app.PathPrefix,
        Maintenance = app.Maintenance,
        MaintenanceMessage = app.MaintenanceMessage,
    };

    /// <summary>
    /// The extra origins for "Other sites allowed to embed it": bare http(s) origins, normalized, once each, at most
    /// <see cref="MaxFrameAncestors"/>. Returns the first entry that isn't one.
    /// </summary>
    public static (List<string> Origins, string? Invalid) ParseFrameAncestors(string? text)
    {
        var origins = new List<string>();
        foreach (var item in GateRules.SplitList(text))
        {
            if (GateFramingRewrite.NormalizeOrigin(item) is not { } origin)
            {
                return ([], item);
            }

            // The limit counts distinct sites: the same origin typed twice (or in another case) is one.
            if (origins.Contains(origin, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (origins.Count >= MaxFrameAncestors)
            {
                return ([], item);
            }

            origins.Add(origin);
        }

        return (origins, null);
    }

    /// <summary>The ids, once each, when there are at most <see cref="GateRules.MaxAllowed"/> and every one is in <paramref name="existing"/>.</summary>
    private static async Task<List<int>?> ExistingIdsAsync(IEnumerable<int>? ids, IQueryable<int> existing)
    {
        var wanted = (ids ?? []).Distinct().ToList();
        if (wanted.Count > GateRules.MaxAllowed)
        {
            return null;
        }

        var found = await existing.Where(id => wanted.Contains(id)).CountAsync();
        return found == wanted.Count ? wanted : null;
    }
    /// <summary>
    /// A warning for a host-only cookie app on another site than HomePort: its handshake cookies are SameSite=Lax, which a
    /// browser doesn't send inside a HomePort iframe on another site, so the app has to open in its own window. Names the
    /// iframe tabs that show the host (best effort: tabs whose URL is an absolute URL on it). Null when nothing is wrong.
    /// </summary>
    public static string? CrossSiteWarning(string? host, bool hostOnlyCookie, string? portalHost, IEnumerable<Tab> tabs)
    {
        if (!hostOnlyCookie || portalHost is null || GateRules.NormalizeAppHost(host) is not { } name || GateRules.IsSameSite(name, portalHost))
        {
            return null;
        }

        var framed = tabs
            .Where(tab => tab.Type == TabType.Iframe && new[] { tab.Url, tab.LocalUrl }.Any(url =>
                Uri.TryCreate(url, UriKind.Absolute, out var uri) && GateSettings.NormalizeHostName(uri.HostName()) == name))
            .Select(tab => tab.Name)
            .ToList();
        var warning = $"{name} is on a different site than HomePort ({portalHost}), so its host-only cookie sign-in only works when the app opens in its own window, not inside a HomePort tab.";
        return framed.Count == 0 ? warning : $"{warning} Iframe tab(s) showing it: {string.Join(", ", framed)}. Make them new-window tabs.";
    }

    /// <summary>
    /// A warning when a host-only cookie app's host names a port: its handshake always returns to the port the apps are
    /// on (<see cref="GateHandshake.AppOrigin"/>), so the app has to be reachable there. Null when nothing is wrong.
    /// </summary>
    public static string? PortWarning(string? host, bool hostOnlyCookie) =>
        hostOnlyCookie && host?.Trim().Contains(':', StringComparison.Ordinal) == true
            ? $"{host.Trim()} names a port, but host-only cookie apps are reached only on the port that HomePort's public address and \"Where your apps are reached\" give them (443 for https by default). Leave the port out and serve the app there through your reverse proxy."
            : null;

    /// <summary>
    /// A warning when LAN networks saved before HomePort refused ones that cover too much (<see cref="GateRules.TooWide"/>)
    /// still do: <paramref name="whose"/> names the list ("The gate's", "sonarr.example.com's"). They keep working until
    /// someone removes them. Null when nothing is wrong.
    /// </summary>
    public static string? LanWarning(string whose, IEnumerable<string?>? lan) =>
        GateRules.TooWideEntries(lan) is { Count: > 0 } wide
            ? $"{whose} LAN networks include {string.Join(", ", wide)}, which cover far more than a home network: anyone there gets in as if they were at home. LAN lists are for your own networks; remove {(wide.Count == 1 ? "it" : "them")}."
            : null;

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}

/// <summary>How many paths an audit entry speaks of, and the ones it names (<see cref="GateAdmin.ReadPaths"/>).</summary>
internal sealed record GateListed(int Count, IReadOnlyList<string> Paths);

/// <summary>
/// What one save opens without HomePort's sign-in (<see cref="GateAdmin.Opening"/>): the audit entries to write after it,
/// one for what anyone reaches, so one security alert however many paths, and one for the LAN. There are none when the
/// save only has to be confirmed.
/// </summary>
internal sealed record GateOpening(IReadOnlyList<(string Action, Func<GatedApp, string> Detail)> Entries);
