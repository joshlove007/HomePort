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
    public int MinGroupId { get; set; } = GroupLevels.User;

    /// <summary>User ids (the page shows their names), never names parsed from text.</summary>
    public IReadOnlyCollection<int> AllowedUserIds { get; set; } = [];

    /// <summary>Group ids (levels), chosen from the existing groups.</summary>
    public IReadOnlyCollection<int> AllowedGroupIds { get; set; } = [];

    public string? LanCidrs { get; set; }
    public string? PathPrefixes { get; set; }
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

        var host = GateRules.NormalizeAppHost(form.Host);
        if (host is null)
        {
            return Invalid("The host must be a host name like sonarr.example.com.");
        }

        var portalHost = Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) ? GateSettings.NormalizeHostName(portal.IdnHost) : null;
        if (host == portalHost)
        {
            return Invalid("That is HomePort's own host; it can't be gated.");
        }

        var (backend, backendError) = GateRules.CheckBackend(form.BackendUrl, form.AllowLocalBackend);
        if (backend is null)
        {
            return Invalid(backendError!);
        }

        var backendHost = GateSettings.NormalizeHostName(backend.IdnHost);
        if (backendHost == host || backendHost == portalHost)
        {
            return Invalid("The backend can't be the gated host or HomePort itself.");
        }

        if (form.MinGroupId is < GroupLevels.Admin or > GroupLevels.AnySignedIn)
        {
            return Invalid("The group must be 0 to 998 (998 is anyone signed in).");
        }

        if (await ExistingIdsAsync(form.AllowedUserIds, db.Users.Select(u => u.Id)) is not { } users)
        {
            return Invalid($"Allowed users must be existing users, at most {GateRules.MaxAllowed}.");
        }

        if (await ExistingIdsAsync(form.AllowedGroupIds, db.Groups.Select(g => g.Id)) is not { } groups)
        {
            return Invalid($"Allowed groups must be existing groups, at most {GateRules.MaxAllowed}.");
        }

        var lan = GateRules.SplitList(form.LanCidrs);
        if (GateRules.ParseNetworks(lan).Invalid is { } badNetwork)
        {
            return Invalid($"Not a LAN network: {badNetwork}");
        }

        var (prefixes, badPrefix) = GateRules.ParsePathPrefixes(form.PathPrefixes);
        if (badPrefix is not null)
        {
            return Invalid($"Not a path prefix: {badPrefix}");
        }

        if (form.Mode == GateMode.Paths && prefixes.Count == 0)
        {
            return Invalid("Paths mode needs at least one path prefix, such as /admin.");
        }

        var (ancestors, badAncestor) = ParseFrameAncestors(form.ExtraFrameAncestors);
        if (badAncestor is not null)
        {
            return Invalid($"Not a site address: {badAncestor}. Use an origin like https://dash.example.com, at most {MaxFrameAncestors}.");
        }

        var (cookieNames, badCookie) = GateCookiePolicy.Parse(form.CookieAllowList);
        if (badCookie is not null)
        {
            return Invalid(badCookie);
        }

        var message = form.MaintenanceMessage?.Trim();
        if (message?.Length > 500)
        {
            return Invalid("The maintenance message is longer than 500 characters.");
        }

        if (await db.GatedApps.AnyAsync(a => a.Host == host && a.Id != (form.Id ?? 0)))
        {
            return new AdminError(StatusCodes.Status409Conflict, $"{host} is already gated.");
        }

        GatedApp app;
        if (form.Id is { } id)
        {
            if (await db.GatedApps.FindAsync(id) is not { } existing)
            {
                return new AdminError(StatusCodes.Status404NotFound, "That app no longer exists.");
            }

            app = existing;
        }
        else if (await db.GatedApps.CountAsync() >= GateRules.MaxApps)
        {
            return new AdminError(StatusCodes.Status409Conflict, $"The gate holds at most {GateRules.MaxApps} apps.");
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

        var entry = db.Entry(app);
        var changed = entry.State == EntityState.Added
            ? null
            : entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name is nameof(GatedApp.Framing) or nameof(GatedApp.ForwardCookies)
                ? $"{p.Metadata.Name} ({p.OriginalValue} -> {p.CurrentValue})"
                : p.Metadata.Name).ToList();
        await db.SaveChangesAsync();
        AdminAudit.Add(db, caller, time, form.Id is null ? "gate.app.create" : "gate.app.update", AdminAudit.Describe("Gated app", app.Id, app.Host, changed));
        await db.SaveChangesAsync();
        return null;
    }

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
