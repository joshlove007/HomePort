using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>The tab editor's choices for a tab's app address (docs/gate.md "HomePort bar and app addresses").</summary>
public sealed class AppAddressRequest
{
    /// <summary>Path mode: "I trust this app with my HomePort session", once per app.</summary>
    public bool ConfirmTrust { get; set; }

    /// <summary>Path mode: the app gets paths without its prefix.</summary>
    public bool StripPrefix { get; set; }

    /// <summary>"Where it really runs": the backend, when it isn't the tab's address (or no longer, once it has its own).</summary>
    public string? Backend { get; set; }

    /// <summary>Turn the built-in gate on as part of the save (the editor asks first; only when LAN networks are set).</summary>
    public bool TurnOnGate { get; set; }
}

/// <summary>The tab editor's address choices and, once saved, what happened: shared by the dialog and the Tabs page.</summary>
public sealed class AppAddressState
{
    public AppAddressRequest Request { get; } = new();

    public AppAddressOutcome? Outcome { get; set; }
}

/// <summary>What the editor shows before a save: where the tab will open, and what's missing for it.</summary>
public sealed record AppAddressPlan
{
    /// <summary>The tab opens "this window, with a HomePort bar".</summary>
    public bool Wanted { get; init; }

    /// <summary>The app HomePort made for the tab earlier, if any.</summary>
    public GatedApp? Existing { get; init; }

    /// <summary>The tab's address already is a gated app an admin added (with or without the bar): HomePort leaves it alone.</summary>
    public GatedApp? Manual { get; init; }

    /// <summary>The public address the tab gets, such as <c>https://jellyfin.example.com/</c> or <c>https://homeport.example.com/jellyfin/</c>.</summary>
    public string? Address { get; init; }

    public string? Host { get; init; }

    /// <summary>Path mode: the prefix on HomePort's host; null for a subdomain.</summary>
    public string? Prefix { get; init; }

    public string? Backend { get; init; }

    /// <summary>The app domain and its last wildcard test, for the editor's explanation.</summary>
    public string? Domain { get; init; }

    public WildcardCheck? Wildcard { get; init; }

    /// <summary>Path mode without the app's confirmation yet.</summary>
    public bool NeedsTrust { get; init; }

    public bool GateOn { get; init; }

    /// <summary>The gate is off but has LAN networks, so the editor may offer to turn it on.</summary>
    public bool CanTurnOnGate { get; init; }

    /// <summary>Why the address can't be set up (nothing is saved), or null.</summary>
    public string? Problem { get; init; }

    /// <summary>Things worth knowing that don't stop it: a name taken, guests that can't pass the gate.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>What a save did to the tab's app address, for the editor to show right away.</summary>
public sealed record AppAddressOutcome(string Action, string? Address, bool PathMode, IReadOnlyList<string> Notes)
{
    /// <summary>Path mode: what testing the app through its new address found (<see cref="AppAddressTest"/>).</summary>
    public AppAddressReport? Report { get; init; }

    public int? AppId { get; init; }
}

/// <summary>
/// One click from the tab editor (docs/gate.md "HomePort bar and app addresses"): a tab that opens "this window, with a
/// HomePort bar" gets a gated app of its own, marked with the tab's id (<see cref="GatedApp.TabId"/>), so the tab editor
/// only ever changes or removes apps it made. Its address is a subdomain of the app domain when a wildcard reaches
/// HomePort (<see cref="WildcardProbe"/>), else a path on HomePort's own host, which needs the Admin's confirmation once
/// (the app then shares HomePort's origin). The app lets in the tab's group, signed in, with the gate's default bar style;
/// the tab's address becomes the app's. Admins only, like every gate change; audited.
/// </summary>
internal static class AppAddresses
{
    private const int MaxSuffix = 50;

    public static bool IsThisWindow(Tab tab) => tab.Type == TabType.NewWindow && tab.SameWindow;

    /// <summary>Where the tab would open and what's missing, without changing anything.</summary>
    public static async Task<AppAddressPlan> PlanAsync(HomePortDb db, IServiceProvider services, Tab tab, AppAddressRequest request, CancellationToken cancellationToken = default)
    {
        var options = services.GetRequiredService<HomePortOptions>();
        var existing = tab.Id == 0 ? null : await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.TabId == tab.Id, cancellationToken);
        if (!IsThisWindow(tab))
        {
            return new AppAddressPlan { Existing = existing };
        }

        if (!Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal))
        {
            return new AppAddressPlan { Wanted = true, Existing = existing, Problem = "Set HomePort__PublicUrl first: app addresses are made from it." };
        }

        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var portalHost = GateSettings.NormalizeHostName(portal.IdnHost);
        var domain = WildcardProbe.AppDomain(settings, options.PublicUrl);
        var wildcard = settings.Wildcard is { } check && check.Domain == domain ? check : null;
        var plan = new AppAddressPlan
        {
            Wanted = true,
            Existing = existing,
            Domain = domain,
            Wildcard = wildcard,
            GateOn = settings.ProxyEnabled,
            CanTurnOnGate = !settings.ProxyEnabled && settings.LanNetworks.Count > 0,
        };

        // A tab that already points at a gated app someone added by hand keeps using it.
        var tabAddress = TabAddress(tab);
        if (existing is null && Uri.TryCreate(tabAddress, UriKind.Absolute, out var current) &&
            await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.TabId == null && a.PathPrefix == null && a.Host == GateSettings.NormalizeHostName(current.IdnHost), cancellationToken) is { } manual)
        {
            return plan with { Manual = manual };
        }

        // The tab's address is where people start, perhaps a page in the app (http://nas:8096/web/index.html), and the gate
        // puts every request's path after the backend's: only an address without a page can be taken as the backend.
        var fromTab = string.IsNullOrWhiteSpace(request.Backend) && existing is null;
        if (fromTab && Uri.TryCreate(tabAddress, UriKind.Absolute, out var entry) && entry.Scheme is "http" or "https" &&
            (entry.AbsolutePath != "/" || entry.Query.Length > 0 || entry.Fragment.Length > 0))
        {
            return plan with
            {
                Problem = $"The tab's address opens {entry.PathAndQuery}{entry.Fragment}, a page in the app, so it can't tell where the app " +
                          $"runs. Under Advanced, enter where it really runs: its address without a page, such as {entry.GetLeftPart(UriPartial.Authority)}/ " +
                          "(with a base path only if the app has one). The tab then opens the app's start page on its new address.",
            };
        }

        var backendText = string.IsNullOrWhiteSpace(request.Backend) ? existing?.BackendUrl ?? tabAddress : request.Backend.Trim();
        var (backend, backendError) = GateRules.CheckBackend(backendText, existing?.AllowLocalBackend ?? false);
        if (backend is null)
        {
            return plan with { Problem = $"Where it really runs: {backendError}" };
        }

        var backendHost = GateSettings.NormalizeHostName(backend.IdnHost);
        if (backendHost == portalHost)
        {
            return plan with { Problem = "Where it really runs is HomePort's own address. Enter the app's own address, such as http://192.168.1.10:8096." };
        }

        var notes = new List<string>();
        if (tab.GroupId > GroupLevels.AnySignedIn)
        {
            notes.Add("Guests see this tab, but the app needs a sign-in: anyone signed in gets through.");
        }

        if (existing is not null)
        {
            if (backendHost == existing.Host)
            {
                return plan with { Problem = SelfProxy(existing.Host) };
            }

            var address = existing.PathPrefix is { } kept ? PathAddress(portal, kept) : HostAddress(portal, existing.Host);
            return plan with
            {
                Address = address, Host = existing.Host, Prefix = existing.PathPrefix, Backend = backend.AbsoluteUri,
                NeedsTrust = existing.PathPrefix is not null && !existing.SameOriginConfirmed && !request.ConfirmTrust, Notes = notes,
            };
        }

        var slug = AppSlugs.For(tab.Name);
        if (wildcard is { Works: true } && domain is not null)
        {
            var taken = (await db.GatedApps.AsNoTracking().Where(a => a.PathPrefix == null).Select(a => a.Host).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            var host = Free(slug, candidate => $"{candidate}.{domain}", name => taken.Contains(name) || name == portalHost);
            if (host is null)
            {
                return plan with { Problem = $"Every name from {slug}.{domain} to {slug}-{MaxSuffix}.{domain} is taken. Rename the tab." };
            }

            // The gate would send the app's requests back to itself.
            if (backendHost == host)
            {
                return plan with { Problem = SelfProxy(host) };
            }

            if (host != $"{slug}.{domain}")
            {
                notes.Add($"{slug}.{domain} is already an app on the gate, so this tab gets {host}.");
            }

            return plan with { Address = HostAddress(portal, host), Host = host, Backend = backend.AbsoluteUri, Notes = notes };
        }

        var reserved = AppSlugs.Reserved(services);
        var prefixes = (await db.GatedApps.AsNoTracking().Where(a => a.PathPrefix != null).Select(a => a.PathPrefix!).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var under = reserved.Contains(slug) ? $"/{AppSlugs.FallbackSegment}/" : "/";
        if (under != "/")
        {
            notes.Add($"/{slug}/ is one of HomePort's own addresses, so this tab gets {under}{slug}/ instead.");
        }

        var prefix = Free(slug, candidate => under + candidate, prefixes.Contains);
        if (prefix is null)
        {
            return plan with { Problem = $"Every path from {under}{slug} to {under}{slug}-{MaxSuffix} is taken. Rename the tab." };
        }

        // Never a prefix the gate would refuse to serve (it would leave the tab on a dead address).
        if (!GateConfig.IsUsablePrefix(prefix, reserved))
        {
            return plan with { Problem = $"{prefix}/ can't be an app's address on HomePort's host. Rename the tab." };
        }

        if (prefix != under + slug)
        {
            notes.Add($"{under}{slug}/ is already another app's, so this tab gets {prefix}/.");
        }

        return plan with
        {
            Address = PathAddress(portal, prefix), Host = portalHost, Prefix = prefix, Backend = backend.AbsoluteUri,
            NeedsTrust = !request.ConfirmTrust, Notes = notes,
        };
    }

    /// <summary>
    /// Brings the tab's app in line with the tab, inside the tab save's transaction (<paramref name="tab"/> is the tracked,
    /// saved row): creates or updates it for a "this window" tab, removes it (and gives the tab back its app's own address)
    /// otherwise. Returns what happened, or why nothing may be saved.
    /// </summary>
    public static async Task<(AppAddressOutcome? Outcome, AdminError? Error)> SyncAsync(
        HomePortDb db, IServiceProvider services, CurrentUser caller, TimeProvider time, Tab tab, AppAddressRequest request)
    {
        var plan = await PlanAsync(db, services, tab, request);
        var admin = IsAdmin(caller);
        if (!plan.Wanted)
        {
            if (plan.Existing is not { } old)
            {
                return (null, null);
            }

            if (!admin)
            {
                return (null, OnlyAdmins);
            }

            var app = await db.GatedApps.FindAsync(old.Id);
            db.GatedApps.Remove(app!);
            await db.GateHandshakeCodes.Where(c => c.AppId == old.Id).ExecuteDeleteAsync();
            if (PointsAt(tab.Url, old))
            {
                tab.Url = old.BackendUrl;
            }

            AdminAudit.Add(db, caller, time, "gate.app.delete", Describe(old, tab, ["removed with the tab's app address"]));
            await db.SaveChangesAsync();
            return (new AppAddressOutcome("Removed", tab.Url, false, [$"{Shown(old)} is gone from the gate; the tab opens {old.BackendUrl} again."]), null);
        }

        if (plan.Manual is { } manual)
        {
            return (new AppAddressOutcome("Uses", tab.Url, false, [$"{manual.Host} is already on the gate; the tab keeps using it."]) { AppId = manual.Id }, null);
        }

        if (!admin)
        {
            // A co-admin can still save a tab whose app needs nothing new; anything for the gate needs an Admin. That
            // includes the tab's address, which is the app's (flipping "Opens" back and forth unlocks it in the editor).
            return plan.Existing is { } same && plan.Backend == same.BackendUrl && same.MinGroupId == GroupFor(tab) && PointsAt(tab.Url, same)
                ? (null, null)
                : (null, plan.Existing is null ? null : OnlyAdmins);
        }

        if (plan.Problem is { } problem)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, problem));
        }

        if (plan.NeedsTrust)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity,
                "This app would share HomePort's address. Confirm that you trust it with your HomePort session, or set up a wildcard so it gets an address of its own."));
        }

        var settingsStore = services.GetRequiredService<SettingsStore>();
        // Only a new app needs the gate running; changing or removing one works with it off too, unless the editor's
        // "Turn on the built-in gate" box was ticked, which is honored either way.
        if (!plan.GateOn && (plan.Existing is null || request.TurnOnGate))
        {
            if (!request.TurnOnGate || !plan.CanTurnOnGate)
            {
                return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, plan.CanTurnOnGate
                    ? "The built-in gate is off. Turn it on to give this tab its address."
                    : "The built-in gate is off and has no LAN networks yet. Set it up on Admin > Gate first."));
            }

            var gate = await settingsStore.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            await settingsStore.SaveAsync(GateSettings.Section, gate);
            AdminAudit.Add(db, caller, time, "gate.proxy", $"Built-in gate on, {gate.LanNetworks.Count} LAN network(s) (from the tab editor)");
        }

        var created = plan.Existing is null;
        var row = created ? null : await db.GatedApps.FindAsync(plan.Existing!.Id);
        if (row is null)
        {
            var defaults = await settingsStore.GetAsync<GateSettings>(GateSettings.Section);
            row = new GatedApp
            {
                Host = plan.Host!,
                BackendUrl = plan.Backend!,
                PathPrefix = plan.Prefix,
                TabId = tab.Id,
                Mode = GateMode.Gate,
                InjectBar = true,
                BarStyle = Enum.IsDefined(defaults.BarStyle) ? defaults.BarStyle : GateBarStyle.Pill,
                // A subdomain the session cookie doesn't reach (no HomePort__CookieDomain over it) signs in through the
                // host-only cookie handshake instead.
                HostOnlyCookie = plan.Prefix is null && !CookieReaches(services.GetRequiredService<HomePortOptions>().CookieDomain, plan.Host!),
            };
            db.GatedApps.Add(row);
        }

        row.BackendUrl = plan.Backend!;
        row.MinGroupId = GroupFor(tab);
        if (row.PathPrefix is not null)
        {
            row.StripPathPrefix = request.StripPrefix;
        }

        var trusted = row.PathPrefix is not null && !row.SameOriginConfirmed;
        row.SameOriginConfirmed |= row.PathPrefix is not null;
        var changed = created ? null : db.Entry(row).Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToList();
        tab.Url = plan.Address;
        await db.SaveChangesAsync();
        if (created || changed!.Count > 0)
        {
            AdminAudit.Add(db, caller, time, created ? "gate.app.create" : "gate.app.update", Describe(row, tab, changed));
        }

        if (trusted)
        {
            AdminAudit.Add(db, caller, time, "gate.app.trust", $"{Describe(row, tab, null)}: trusted with HomePort sessions (path mode, shares HomePort's origin)");
        }

        await db.SaveChangesAsync();
        return (new AppAddressOutcome(created ? "Created" : "Updated", plan.Address, row.PathPrefix is not null, plan.Notes) { AppId = row.Id }, null);
    }

    /// <summary>
    /// Before a tab is deleted (same transaction): its app address on the gate goes with it. That's a gate change, so a tab
    /// that has one takes an Admin; anyone else gets the error and nothing is removed. Returns whether an app was removed
    /// (reload the gate after the commit).
    /// </summary>
    public static async Task<(bool Removed, AdminError? Error)> RemoveForDeletedTabAsync(HomePortDb db, CurrentUser caller, TimeProvider time, Tab tab)
    {
        var apps = await db.GatedApps.Where(a => a.TabId == tab.Id).ToListAsync();
        if (apps.Count == 0)
        {
            return (false, null);
        }

        if (!IsAdmin(caller))
        {
            return (false, new AdminError(StatusCodes.Status403Forbidden, "This tab has an app address on the gate, so only an Admin can delete it."));
        }

        foreach (var app in apps)
        {
            db.GatedApps.Remove(app);
            await db.GateHandshakeCodes.Where(c => c.AppId == app.Id).ExecuteDeleteAsync();
            AdminAudit.Add(db, caller, time, "gate.app.delete", Describe(app, tab, ["removed with its tab"]));
        }

        return (true, null);
    }

    /// <summary>Whether HomePort's session cookie, set for <paramref name="cookieDomain"/> (<c>.example.com</c>), is sent to <paramref name="host"/>.</summary>
    internal static bool CookieReaches(string? cookieDomain, string host) =>
        cookieDomain?.Trim().TrimStart('.').ToLowerInvariant() is { Length: > 0 } domain && (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal));

    /// <summary>A full Admin, as every gate change needs: an API token scoped below admin never counts, whatever its level.</summary>
    public static bool IsAdmin(CurrentUser caller) => caller.GroupId == GroupLevels.Admin && !caller.IsScopedToken;

    /// <summary>
    /// For the Organizr-compatible tab routes, inside their transaction: a tab with an app address on the gate keeps it in
    /// step (<see cref="SyncAsync"/>: removed when the tab no longer opens "this window", the group kept equal), and only
    /// an Admin may change how it opens or who sees it. Tabs without one are left as they are (the API never makes one).
    /// Returns whether the gate changed (reload it after the commit), or the error.
    /// </summary>
    public static async Task<(bool Changed, AdminError? Error)> SyncFromApiAsync(HomePortDb db, IServiceProvider services, CurrentUser caller, TimeProvider time, Tab tab)
    {
        if (await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.TabId == tab.Id) is not { } app)
        {
            return (false, null);
        }

        // The API can't say where the app really runs, so it can't move a "this window" tab's address either.
        if (IsThisWindow(tab) && !PointsAt(tab.Url, app))
        {
            return (false, new AdminError(StatusCodes.Status422UnprocessableEntity,
                "This tab's address is its app address on the gate. Change where it really runs in the tab editor."));
        }

        var (outcome, error) = await SyncAsync(db, services, caller, time, tab, new AppAddressRequest { StripPrefix = app.StripPathPrefix });
        return (outcome is not null, error);
    }

    /// <summary>The highest group the gate lets in for a tab: the tab's own, or anyone signed in for a guests' tab.</summary>
    public static int GroupFor(Tab tab) => Math.Clamp(tab.GroupId, GroupLevels.Admin, GroupLevels.AnySignedIn);

    public static string HostAddress(Uri portal, string host) =>
        portal.IsDefaultPort ? $"{portal.Scheme}://{host}/" : $"{portal.Scheme}://{host}:{portal.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}/";

    public static string PathAddress(Uri portal, string prefix) => $"{portal.GetLeftPart(UriPartial.Authority)}{prefix}/";

    private static string SelfProxy(string host) =>
        $"Where it really runs is {host}, the address the app gets on the gate. Enter the app's own address, such as http://192.168.1.10:8096.";

    /// <summary>The tab's address as the portal uses it: <see cref="Tab.Url"/>, or the local one when that's empty.</summary>
    private static string? TabAddress(Tab tab) => (string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url)?.Trim();

    private static string Shown(GatedApp app) => app.Host + app.PathPrefix;

    /// <summary>The tab's address is the app's own (its host, or a path under its prefix).</summary>
    internal static bool PointsAt(string? url, GatedApp app) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && GateSettings.NormalizeHostName(uri.IdnHost) == app.Host &&
        (app.PathPrefix is null || GatePathPrefix.IsUnder(uri.AbsolutePath, app.PathPrefix));

    private static string Describe(GatedApp app, Tab tab, IEnumerable<string>? changed) =>
        AdminAudit.Describe("Gated app", app.Id, Shown(app), changed) + $" (for tab \"{tab.Name}\")";

    private static readonly AdminError OnlyAdmins =
        new(StatusCodes.Status403Forbidden, "This tab has an app address on the gate, so only an Admin can change how it opens, who sees it or where it runs.");

    /// <summary>
    /// The first of <c>slug</c>, <c>slug-2</c>, ... whose <paramref name="name"/> isn't taken, or null. A numbered slug is
    /// shortened to stay within <see cref="AppSlugs.MaxLength"/>, as the gate requires.
    /// </summary>
    private static string? Free(string slug, Func<string, string> name, Func<string, bool> taken)
    {
        for (var i = 1; i <= MaxSuffix; i++)
        {
            var suffix = i == 1 ? string.Empty : "-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var stem = slug.Length + suffix.Length > AppSlugs.MaxLength ? slug[..(AppSlugs.MaxLength - suffix.Length)].TrimEnd('-') : slug;
            var candidate = name(stem + suffix);
            if (!taken(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
