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
    public string? AllowedUsers { get; set; }
    public string? AllowedGroups { get; set; }
    public string? LanCidrs { get; set; }
    public string? PathPrefixes { get; set; }
    public bool PreserveHost { get; set; } = true;
    public bool PassPortalCookies { get; set; }
    public bool HostOnlyCookie { get; set; }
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

        if (await AllowedUsersAsync(db, form.AllowedUsers) is not { } users)
        {
            return Invalid("Allowed users must be existing user names.");
        }

        if (await AllowedGroupsAsync(db, form.AllowedGroups) is not { } groups)
        {
            return Invalid("Allowed groups must be existing group levels.");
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
        app.HostOnlyCookie = form.HostOnlyCookie;
        app.Enabled = form.Enabled;
        app.Maintenance = form.Maintenance;
        app.MaintenanceMessage = string.IsNullOrEmpty(message) ? null : message;

        var changed = db.Entry(app).State == EntityState.Added
            ? null
            : db.Entry(app).Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToList();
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

    /// <summary>Turns a stored app back into the form.</summary>
    public static GateAppForm ToForm(GatedApp app, IReadOnlyDictionary<int, string> usernames) => new()
    {
        Id = app.Id,
        Host = app.Host,
        BackendUrl = app.BackendUrl,
        AllowLocalBackend = app.AllowLocalBackend,
        AcceptAnyCertificate = app.AcceptAnyCertificate,
        Mode = app.Mode,
        MinGroupId = app.MinGroupId,
        AllowedUsers = string.Join(", ", app.AllowedUserIds.Select(id => usernames.GetValueOrDefault(id, $"#{id}"))),
        AllowedGroups = string.Join(", ", app.AllowedGroupIds),
        LanCidrs = string.Join(", ", app.LanCidrs),
        PathPrefixes = string.Join(", ", app.PathPrefixes),
        PreserveHost = app.PreserveHost,
        PassPortalCookies = app.PassPortalCookies,
        HostOnlyCookie = app.HostOnlyCookie,
        Enabled = app.Enabled,
        Maintenance = app.Maintenance,
        MaintenanceMessage = app.MaintenanceMessage,
    };

    private static async Task<List<int>?> AllowedUsersAsync(HomePortDb db, string? text)
    {
        var names = GateRules.SplitList(text);
        if (names.Count > GateRules.MaxAllowed)
        {
            return null;
        }

        var ids = new List<int>();
        foreach (var name in names)
        {
            // "#5" is how the page shows a user id whose account has no name it could look up.
            int? id = name.StartsWith('#') && int.TryParse(name[1..], System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? await db.Users.Where(u => u.Id == number).Select(u => (int?)u.Id).FirstOrDefaultAsync()
                : await db.Users.Where(u => u.Username == name).Select(u => (int?)u.Id).FirstOrDefaultAsync();
            if (id is null)
            {
                return null;
            }

            ids.Add(id.Value);
        }

        return [.. ids.Distinct()];
    }

    private static async Task<List<int>?> AllowedGroupsAsync(HomePortDb db, string? text)
    {
        var entries = GateRules.SplitList(text);
        if (entries.Count > GateRules.MaxAllowed)
        {
            return null;
        }

        var ids = new List<int>();
        foreach (var entry in entries)
        {
            if (!int.TryParse(entry, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ||
                !await db.Groups.AnyAsync(g => g.Id == id))
            {
                return null;
            }

            ids.Add(id);
        }

        return [.. ids.Distinct()];
    }

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}
