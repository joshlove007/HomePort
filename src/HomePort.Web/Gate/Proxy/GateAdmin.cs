using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>An app as the admin page edits it: lists are text, user names stand for user ids.</summary>
internal sealed class GateAppForm
{
    public int? Id { get; set; }
    public string Host { get; set; } = string.Empty;
    public string BackendUrl { get; set; } = string.Empty;
    public bool AllowLocalBackend { get; set; }
    public bool AcceptAnyCertificate { get; set; }
    public GateMode Mode { get; set; } = GateMode.Gate;

    /// <summary>A new app starts as Admins only, the safest group: the form makes whoever adds it choose who else gets in.</summary>
    public int MinGroupId { get; set; } = GroupLevels.Admin;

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

    public bool HostOnlyCookie { get; set; }
    public GateFraming Framing { get; set; }

    /// <summary>Origins, separated by commas, spaces or lines.</summary>
    public string? ExtraFrameAncestors { get; set; }

    public bool FixHttpRedirects { get; set; }
    public bool InjectBar { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Maintenance { get; set; }
    public string? MaintenanceMessage { get; set; }
}

/// <summary>
/// The changes Admin > Gate makes. Each runs inside <see cref="Components.Admin.AdminPage.ChangeAsync"/> (one transaction,
/// caller re-read) and only for full Admins: the gate decides who reaches other apps. Callers reload
/// <see cref="GateConfig"/> after a successful change.
/// </summary>
internal static class GateAdmin
{
    public const int MaxFrameAncestors = 20;

    /// <summary>
    /// Who <paramref name="minGroupId"/> lets in, in words, for the form: the group and every group with a lower number
    /// (<paramref name="groups"/> gives their names), or anyone signed in. Only where the app's group decides
    /// (<see cref="GateAccess"/>): LAN clients the mode lets in, paths <c>paths</c> mode leaves open, public and LAN-only
    /// path rules and rules with a group of their own don't use it, and a <c>lan-only</c> app never does.
    /// </summary>
    public static string WhoGetsIn(int minGroupId, IReadOnlyList<(int Id, string Name)> groups)
    {
        string who;
        if (minGroupId == GroupLevels.AnySignedIn)
        {
            who = "anyone signed in can open it, whatever their group";
        }
        else if (minGroupId == GroupLevels.Admin)
        {
            who = "only Admins can open it, plus the users and groups allowed below";
        }
        else
        {
            var names = groups.Where(g => g.Id <= minGroupId).OrderBy(g => g.Id).Select(g => g.Name).ToList();
            var groupNames = names.Count > 0 ? string.Join(", ", names) : $"groups 0 to {minGroupId}";
            who = $"{groupNames} can open it (group {minGroupId} and every group with a lower number), plus the users and groups allowed below";
        }

        return $"Where the app's group applies, {who}. It doesn't cover LAN clients the mode lets in without signing in, " +
               "paths left open or marked public or LAN only, or path rules with a group of their own." +
               (minGroupId == GroupLevels.Admin ? " Choose a higher group to let more people in." : string.Empty);
    }

    public static async Task<AdminError?> SaveSettingsAsync(HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, bool proxyEnabled, string? lanText)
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
        AdminAudit.Add(db, caller, time, "gate.proxy", $"Built-in gate {(proxyEnabled ? "on" : "off")}, {lan.Count} LAN network(s)");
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

        await db.SaveChangesAsync();
        AdminAudit.Add(db, caller, time, changed is null ? "gate.app.create" : "gate.app.update", AdminAudit.Describe("Gated app", app!.Id, app.Host, changed));
        await db.SaveChangesAsync();
        return null;
    }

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

        var changed = entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name is nameof(GatedApp.Framing) or nameof(GatedApp.ForwardCookies) or nameof(GatedApp.Mode)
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
        var host = GateRules.NormalizeAppHost(form.Host);
        if (host is null)
        {
            return Fail("The host must be a host name like sonarr.example.com.");
        }

        var portalHost = Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) ? GateSettings.NormalizeHostName(portal.IdnHost) : null;
        if (host == portalHost)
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

        var message = form.MaintenanceMessage?.Trim();
        if (message?.Length > 500)
        {
            return Fail("The maintenance message is longer than 500 characters.");
        }

        if (await db.GatedApps.AnyAsync(a => a.Host == host && a.Id != (form.Id ?? 0)))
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
        app.MinGroupId = form.MinGroupId;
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
        app.HostOnlyCookie = form.HostOnlyCookie;
        app.Framing = Enum.IsDefined(form.Framing) ? form.Framing : GateFraming.AppDecides;
        app.ExtraFrameAncestors = ancestors;
        app.FixHttpRedirects = form.FixHttpRedirects;
        app.InjectBar = form.InjectBar;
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
        AdminAudit.Add(db, caller, time, "gate.app.delete", AdminAudit.Describe("Gated app", app.Id, app.Host));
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
        Enabled = app.Enabled,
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
