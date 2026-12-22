using HomePort.Data;
using HomePort.Web.Admin;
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
internal static class GateAdmin
{
    public const int MaxFrameAncestors = 20;

    public static async Task<AdminError?> SaveSettingsAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, bool proxyEnabled, string? lanText, AdminCall? call = null)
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

    public static async Task<AdminError?> SaveAppAsync(HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, GateAppForm form)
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

        var madePublic = BecomesPublic(db, app!);
        await db.SaveChangesAsync();
        AdminAudit.Add(db, caller, time, changed is null ? "gate.app.create" : "gate.app.update", AdminAudit.Describe("Gated app", app!.Id, app.Host, changed));
        if (madePublic)
        {
            AdminAudit.Add(db, caller, time, PublicAction, PublicDetail(app));
        }

        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>
    /// Written next to an app's <c>gate.app.create</c> or <c>gate.app.update</c> entry when that save made it public; the
    /// security alerts raise "An app was made public" from it (<c>AuditAlerts</c>).
    /// </summary>
    public const string PublicAction = "gate.app.public";

    /// <summary>
    /// Whether an app in <paramref name="mode"/> lets anyone open its front page without signing in to HomePort: No
    /// sign-in mode, or sign-in on some paths unless one of them is <c>/</c> (which covers every path).
    /// </summary>
    public static bool IsPublic(GateMode mode, IReadOnlyCollection<string> pathPrefixes) =>
        mode == GateMode.Open || (mode == GateMode.Paths && !pathPrefixes.Contains("/"));

    /// <summary>
    /// Whether saving the tracked <paramref name="app"/> makes it public (<see cref="IsPublic"/>) when it wasn't: a new app
    /// that is, or a change of mode or paths that makes it so. Call it before the save, while the entry still knows what
    /// the app was; then add <see cref="PublicAction"/> with <see cref="PublicDetail"/>.
    /// </summary>
    internal static bool BecomesPublic(HomePortDb db, GatedApp app)
    {
        var entry = db.Entry(app);
        return IsPublic(app.Mode, app.PathPrefixes) &&
               (entry.State == EntityState.Added ||
                !IsPublic(entry.Property(a => a.Mode).OriginalValue, entry.Property(a => a.PathPrefixes).OriginalValue));
    }

    /// <summary>The <see cref="PublicAction"/> entry's detail: the app by id and address (the alert reads the address).</summary>
    internal static string PublicDetail(GatedApp app) =>
        AdminAudit.Describe("Gated app", app.Id, app.Host + app.PathPrefix) + ": anyone who finds it can reach it without signing in to HomePort";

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

        var portalHost = Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) ? GateSettings.NormalizeHostName(portal.IdnHost) : null;
        if (host == portalHost && pathApp is null)
        {
            return Fail("That is HomePort's own host; it can't be gated.");
        }

        var (backend, backendError) = GateRules.CheckBackend(form.BackendUrl, form.AllowLocalBackend);
        if (backend is null)
        {
            return Fail(backendError!);
        }

        var backendHost = GateSettings.NormalizeHostName(backend.IdnHost);
        if (backendHost == host || backendHost == portalHost)
        {
            return Fail("The backend can't be the gated host or HomePort itself.");
        }

        if (!Enum.IsDefined(form.Mode))
        {
            return Fail("Pick a mode.");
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

        var (prefixes, badPrefix) = GateRules.ParsePathPrefixes(form.PathPrefixes);
        if (badPrefix is not null)
        {
            return Fail($"Not a path prefix: {badPrefix}");
        }

        if (form.Mode == GateMode.Paths && prefixes.Count == 0)
        {
            return Fail("Paths mode needs at least one path prefix, such as /admin.");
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
            return Fail("LAN only needs LAN networks: list them for this app, or under the gate's LAN networks first.");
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
        app.Framing = Enum.IsDefined(form.Framing) ? form.Framing : GateFraming.AppDecides;
        app.ExtraFrameAncestors = ancestors;
        app.FixHttpRedirects = form.FixHttpRedirects;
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

    public static async Task<AdminError?> DeleteAppAsync(HomePortDb db, CurrentUser caller, TimeProvider time, int id)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return AdminError.NotAuthorized;
        }

        if (await db.GatedApps.FindAsync(id) is not { } app)
        {
            return null;
        }

        db.GatedApps.Remove(app);
        await db.GateHandshakeCodes.Where(c => c.AppId == id).ExecuteDeleteAsync();
        // An app made for a tab: the tab opens the app's own address again, in a new window, rather than one that's gone.
        if (app.TabId is { } tabId && await db.Tabs.FindAsync(tabId) is { } tab && AppAddresses.PointsAt(tab.Url, app))
        {
            tab.Url = app.BackendUrl;
            tab.SameWindow = false;
            AdminAudit.Add(db, caller, time, "tab.update", AdminAudit.Describe("Tab", tab.Id, tab.Name, ["Url", "SameWindow"]));
        }

        AdminAudit.Add(db, caller, time, "gate.app.delete", AdminAudit.Describe("Gated app", app.Id, app.Host + app.PathPrefix));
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
        PreserveHost = app.PreserveHost,
        PassPortalCookies = app.PassPortalCookies,
        ForwardCookies = app.ForwardCookies,
        CookieAllowList = string.Join(", ", app.CookieAllowList),
        HostOnlyCookie = app.HostOnlyCookie,
        Framing = app.Framing,
        ExtraFrameAncestors = string.Join(", ", app.ExtraFrameAncestors),
        FixHttpRedirects = app.FixHttpRedirects,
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
                Uri.TryCreate(url, UriKind.Absolute, out var uri) && GateSettings.NormalizeHostName(uri.IdnHost) == name))
            .Select(tab => tab.Name)
            .ToList();
        var warning = $"{name} is on a different site than HomePort ({portalHost}), so its host-only cookie sign-in only works when the app opens in its own window, not inside a HomePort tab.";
        return framed.Count == 0 ? warning : $"{warning} Iframe tab(s) showing it: {string.Join(", ", framed)}. Make them new-window tabs.";
    }

    /// <summary>
    /// A warning when a host-only cookie app's host names a port: its handshake always returns to the default port of
    /// HomePort's scheme (443 for https), so the app has to be reachable there. Null when nothing is wrong.
    /// </summary>
    public static string? PortWarning(string? host, bool hostOnlyCookie) =>
        hostOnlyCookie && host?.Trim().Contains(':', StringComparison.Ordinal) == true
            ? $"{host.Trim()} names a port, but host-only cookie apps are reached on the default port only (443 for https). Leave the port out and serve the app there through your reverse proxy."
            : null;

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}
