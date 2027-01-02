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

    /// <summary>"Use HomePort's address instead" was pressed: the path is the last resort, shown only once asked for.</summary>
    public bool UsePath { get; set; }

    /// <summary>Path mode: the app gets paths without its prefix.</summary>
    public bool StripPrefix { get; set; }

    /// <summary>"Where it really runs": the backend, when it isn't the tab's address (or no longer, once it has its own).</summary>
    public string? Backend { get; set; }

    /// <summary>Turn the built-in gate on as part of the save (the editor asks first; only when LAN networks are set).</summary>
    public bool TurnOnGate { get; set; }

    /// <summary>A tab that opens in a new window gets an address of its own too ("this window" tabs always do).</summary>
    public bool OwnAddress { get; set; }

    /// <summary>The subdomain's first label the admin chose (<c>jellyfin</c>); null makes one from the tab's name.</summary>
    public string? Name { get; set; }

    /// <summary>The HomePort bar on the app's pages; null keeps the app's (a new app starts with the gate's default style).</summary>
    public GateBarChoice? Bar { get; set; }

    /// <summary>The top bar makes room for itself (pushes the page and its fixed header down); null keeps the app's.</summary>
    public bool? BarMakesRoom { get; set; }

    /// <summary>
    /// "Let the app sign people in itself": the app's mode is <see cref="GateMode.Open"/> (no HomePort sign-in) instead of
    /// <see cref="GateMode.Gate"/>; null keeps the app's. Only for an app with a subdomain whose mode is one of those two.
    /// </summary>
    public bool? AppSignsIn { get; set; }

    /// <summary>Where it really runs may be this computer or a link-local address (HomePort's own container, say).</summary>
    public bool AllowLocalBackend { get; set; }

    /// <summary>
    /// A subdomain <see cref="AppAddresses.CheckHostAsync"/> found reaching this HomePort, before the save's transaction, so
    /// the save doesn't ask again while it holds the database.
    /// </summary>
    public string? CheckedHost { get; set; }

    /// <summary>A copy, for working out what another choice would give without touching this one.</summary>
    public AppAddressRequest Copy() => (AppAddressRequest)MemberwiseClone();
}

/// <summary>The tab editor's address choices and, once saved, what happened: shared by the dialog and the Tabs page.</summary>
public sealed class AppAddressState
{
    public AppAddressRequest Request { get; } = new();

    /// <summary>The bar the editor starts a new address with, from the gate's settings; null until it did.</summary>
    public GateBarChoice? DefaultBar { get; set; }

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

    /// <summary>Nothing wrong yet: the tab's address hasn't been filled in, so there's nothing to say about where the app runs.</summary>
    public bool NeedsAddress { get; init; }

    public bool GateOn { get; init; }

    /// <summary>The gate is off but has LAN networks, so the editor may offer to turn it on.</summary>
    public bool CanTurnOnGate { get; init; }

    /// <summary>Why the address can't be set up (nothing is saved), or null.</summary>
    public string? Problem { get; init; }

    /// <summary>Things worth knowing that don't stop it: a name taken, guests that can't pass the gate.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Subdomain mode: the address's first label (<c>jellyfin</c> of <c>jellyfin.example.com</c>).</summary>
    public string? Name { get; init; }

    /// <summary>Subdomain mode: another free name to offer, should this one be taken or go elsewhere on the network.</summary>
    public string? Alternative { get; init; }

    /// <summary>Apps get subdomains: the wildcard for the app domain reaches HomePort (its last test) on the default port.</summary>
    public bool Subdomains { get; init; }

    /// <summary>Without <see cref="Subdomains"/>: why, in words (what the wildcard test found, or HomePort's port).</summary>
    public string? NoSubdomains { get; init; }

    /// <summary>The app HomePort made earlier gets another address on Save (a new name, or a subdomain instead of a path).</summary>
    public bool Moves { get; init; }

    /// <summary>The problem is where the app really runs: the editor shows that field with it.</summary>
    public bool NeedsBackend { get; init; }

    /// <summary>Where it really runs is a local address: the editor offers "Allow a local backend" with it.</summary>
    public bool NeedsLocalBackend { get; init; }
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

    /// <summary>The tab gets an address of its own on the gate: always for "this window", on request for a new window.</summary>
    public static bool WantsAddress(Tab tab, AppAddressRequest request) => IsThisWindow(tab) || (tab.Type == TabType.NewWindow && request.OwnAddress);

    /// <summary>Where the tab would open and what's missing, without changing anything.</summary>
    public static async Task<AppAddressPlan> PlanAsync(HomePortDb db, IServiceProvider services, Tab tab, AppAddressRequest request, CancellationToken cancellationToken = default)
    {
        var options = services.GetRequiredService<HomePortOptions>();
        var existing = tab.Id == 0 ? null : await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.TabId == tab.Id, cancellationToken);
        if (!WantsAddress(tab, request))
        {
            return new AppAddressPlan { Existing = existing };
        }

        if (!Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal))
        {
            return new AppAddressPlan { Wanted = true, Existing = existing, Problem = "Set HomePort__PublicUrl first: app addresses are made from it." };
        }

        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var portalHost = GateSettings.NormalizeHostName(portal.HostName());
        var domain = WildcardProbe.AppDomain(settings, options.PublicUrl);
        var wildcard = settings.Wildcard is { } check && check.Domain == domain ? check : null;
        // A subdomain signs people in through the host cookie handshake, which always comes back on the scheme's default
        // port (GateHandshake): behind a port only HomePort's own address has, apps get a path instead.
        var subdomains = wildcard is { Works: true } && domain is not null && portal.IsDefaultPort;
        var noSubdomains = subdomains ? null
            : wildcard is { Works: true } && !portal.IsDefaultPort
                ? $"HomePort's address uses port {portal.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}, but apps on subdomains sign people in on the " +
                  $"default port ({(portal.Scheme == "https" ? 443 : 80).ToString(System.Globalization.CultureInfo.InvariantCulture)}). Send that port to HomePort too and set " +
                  "HomePort__PublicUrl without a port."
                : wildcard?.Detail ?? $"The wildcard for {domain} hasn't been tested yet.";
        var plan = new AppAddressPlan
        {
            Wanted = true,
            Existing = existing,
            Domain = domain,
            Wildcard = wildcard,
            Subdomains = subdomains,
            NoSubdomains = noSubdomains,
            GateOn = settings.ProxyEnabled,
            CanTurnOnGate = !settings.ProxyEnabled && settings.LanNetworks.Count > 0,
        };

        // A tab that already points at a gated app someone added by hand keeps using it.
        var tabAddress = TabAddress(tab);
        if (existing is null && Uri.TryCreate(tabAddress, UriKind.Absolute, out var current) &&
            await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.TabId == null && a.PathPrefix == null && a.Host == GateSettings.NormalizeHostName(current.HostName()), cancellationToken) is { } manual)
        {
            return plan with { Manual = manual };
        }

        if (existing is null && await db.GatedApps.CountAsync(cancellationToken) >= GateRules.MaxApps)
        {
            return plan with { Problem = $"The gate holds at most {GateRules.MaxApps} apps." };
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
                          $"runs. Enter where it really runs below: its address without a page, such as {entry.GetLeftPart(UriPartial.Authority)}/ " +
                          "(with a base path only if the app has one). The tab then opens the app's start page on its new address.",
                NeedsBackend = true,
            };
        }

        if (fromTab && (string.IsNullOrWhiteSpace(tabAddress) || !Tabs.TabUrls.IsAddress(tabAddress)))
        {
            return plan with { Problem = "Fill in the app's address first, such as http://192.168.1.10:8096.", NeedsAddress = true };
        }

        var backendText = string.IsNullOrWhiteSpace(request.Backend) ? existing?.BackendUrl ?? tabAddress : request.Backend.Trim();
        var (backend, backendError) = GateRules.CheckBackend(backendText, request.AllowLocalBackend || existing?.AllowLocalBackend == true);
        if (backend is null)
        {
            // Only the local check failed: say so in the editor's words, with the switch right there.
            return GateRules.CheckBackend(backendText, allowLocal: true).Url is not null
                ? plan with
                {
                    Problem = "Where it really runs is this computer or a link-local address. Turn on \"Allow a local backend\" if that's intended (HomePort's own container, for one).",
                    NeedsBackend = true, NeedsLocalBackend = true,
                }
                : plan with { Problem = $"Where it really runs: {backendError}", NeedsBackend = true };
        }

        var backendHost = GateSettings.NormalizeHostName(backend.HostName());
        if (backendHost == portalHost)
        {
            return plan with { Problem = "Where it really runs is HomePort's own address. Enter the app's own address, such as http://192.168.1.10:8096.", NeedsBackend = true };
        }

        var notes = new List<string>();
        if (tab.GroupId > GroupLevels.AnySignedIn)
        {
            notes.Add("Guests see this tab, but the app needs a sign-in: anyone signed in gets through.");
        }

        // A name the admin typed only counts for a subdomain; with a path the app keeps the one made from the tab's name.
        var wanted = subdomains && request.Name?.Trim().ToLowerInvariant() is { Length: > 0 } typed ? typed : null;
        if (existing is not null)
        {
            if (backendHost == existing.Host)
            {
                return plan with { Problem = SelfProxy(existing.Host), NeedsBackend = true };
            }

            var label = existing.PathPrefix is null ? Label(existing.Host, domain) : null;
            if (wanted is null || wanted == label)
            {
                var address = existing.PathPrefix is { } kept ? PathAddress(portal, kept) : HostAddress(portal, existing.Host);
                return plan with
                {
                    Address = address, Host = existing.Host, Prefix = existing.PathPrefix, Backend = backend.AbsoluteUri, Name = label,
                    NeedsTrust = existing.PathPrefix is not null && !existing.SameOriginConfirmed && !request.ConfirmTrust, Notes = notes,
                };
            }
        }

        if (subdomains)
        {
            var hosts = await db.GatedApps.AsNoTracking().Where(a => a.PathPrefix == null && a.Id != (existing == null ? 0 : existing.Id))
                .Select(a => a.Host).ToListAsync(cancellationToken);
            var taken = hosts.ToHashSet(StringComparer.Ordinal);
            bool Taken(string name) => taken.Contains(name) || name == portalHost;
            string? host;
            if (wanted is not null)
            {
                if (!AppSlugs.IsName(wanted))
                {
                    return plan with { Problem = $"Use lower-case letters, digits and single hyphens for the name, at most {AppSlugs.MaxLength}, such as jellyfin.", Name = wanted };
                }

                host = $"{wanted}.{domain}";
                if (Taken(host))
                {
                    var free = After(wanted, candidate => $"{candidate}.{domain}", Taken);
                    return plan with
                    {
                        Problem = $"{host} is already {(host == portalHost ? "HomePort's own address" : "an app on the gate")}." + (free is null ? string.Empty : $" Try {free}."),
                        Name = wanted, Alternative = free is null ? null : Label(free, domain),
                    };
                }
            }
            else
            {
                var fromName = AppSlugs.For(tab.Name);
                host = Free(fromName, candidate => $"{candidate}.{domain}", Taken);
                if (host is null)
                {
                    return plan with { Problem = $"Every name from {fromName}.{domain} to {fromName}-{MaxSuffix}.{domain} is taken. Type another name." };
                }

                if (host != $"{fromName}.{domain}")
                {
                    notes.Add($"{fromName}.{domain} is already an app on the gate, so this tab gets {host}.");
                }
            }

            // The gate would send the app's requests back to itself.
            if (backendHost == host)
            {
                return plan with { Problem = SelfProxy(host), NeedsBackend = true };
            }

            var name = Label(host, domain)!;
            var alternative = After(name, candidate => $"{candidate}.{domain}", Taken);
            return plan with
            {
                Address = HostAddress(portal, host), Host = host, Backend = backend.AbsoluteUri, Notes = notes, Name = name,
                Alternative = alternative is null ? null : Label(alternative, domain), Moves = existing is not null,
            };
        }

        if (!IsThisWindow(tab))
        {
            // A path on HomePort's own address shares its origin, too much to take on just to open a new window.
            return plan with
            {
                Problem = "It can't have an address of its own yet, so this tab keeps opening the address above. " + noSubdomains,
            };
        }

        var slug = AppSlugs.For(tab.Name);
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
    /// saved row): creates or updates it for a "this window" tab or a new-window tab that asked for one, removes it (and
    /// gives the tab back its app's own address) otherwise. A subdomain the app doesn't have yet is checked first: a name
    /// with a reverse proxy rule of its own never reaches HomePort. Returns what happened, or why nothing may be saved.
    /// <para>It never removes the app of a tab that was docked through the gate, or may have been (<see cref="Dock.DockApps.KeepsItsGate"/>).
    /// <paramref name="was"/> is how a tab that's there already opened before this change.</para>
    /// </summary>
    public static async Task<(AppAddressOutcome? Outcome, AdminError? Error)> SyncAsync(
        HomePortDb db, IServiceProvider services, CurrentUser caller, TimeProvider time, Tab tab, AppAddressRequest request,
        Func<ConfirmGroup, CancellationToken, Task<AdminError?>> confirm, string? via = null, TabType? was = null)
    {
        string? keeps = null;
        if (tab.Id != 0)
        {
            var docks = await Dock.DockApps.LoadAsync(db, services.GetRequiredService<SettingsStore>(), CancellationToken.None);
            keeps = docks.KeepsItsGate(tab);
            // The gate decides, not what's left of the docked apps: while they can't be read any tab with an app may be docked through it,
            // and afterwards those that have to pair again were. However the tab opens now, its app stays as it is and only follows who sees the tab.
            // While they can't be read, a tab in a frame stays in one: afterwards nothing else would tell it from a tab that never was docked.
            if (docks.StateOf(tab) is Dock.DockState.Unknown or Dock.DockState.WaitsOnGate && await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(app => app.TabId == tab.Id) is { } own)
            {
                if (tab.Type != TabType.Iframe && (docks.Damaged && was == TabType.Iframe || !KeepsApp(await PlanAsync(db, services, tab, request), request, own)))
                {
                    return (null, new AdminError(StatusCodes.Status409Conflict, keeps!));
                }

                return IsAdmin(caller) || PointsAt(tab.Url, own) ? await SyncGatedAsync(db, caller, time, tab, via) : (null, OnlyAdmins);
            }

            if (docks.Apps.GetValueOrDefault(tab.Id) is { Gated: true } dock && Dock.DockApps.Applies(tab, dock))
            {
                return await SyncGatedAsync(db, caller, time, tab, via);
            }
        }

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

            if (keeps is not null)
            {
                return (null, new AdminError(StatusCodes.Status409Conflict, keeps));
            }

            var app = await db.GatedApps.FindAsync(old.Id);
            await GateHeaderRules.DropSecretsAsync(db, app!.HeaderRules, []);
            db.GatedApps.Remove(app);
            await db.GateHandshakeCodes.Where(c => c.AppId == old.Id).ExecuteDeleteAsync();
            if (PointsAt(tab.Url, old))
            {
                tab.Url = old.BackendUrl;
            }

            AdminAudit.Add(db, caller, time, "gate.app.delete", Describe(old, tab, ["removed with the tab's app address"]), via);
            await db.SaveChangesAsync();
            return (new AppAddressOutcome("Removed", tab.Url, false, [$"{Shown(old)} is gone from the gate; the tab opens {tab.Url} instead."]), null);
        }

        if (plan.Manual is { } manual)
        {
            return (new AppAddressOutcome("Uses", tab.Url, false, [$"{manual.Host} is already on the gate; the tab keeps using it."]) { AppId = manual.Id }, null);
        }

        if (!admin)
        {
            // A co-admin can still save a tab whose app needs nothing new; anything for the gate needs an Admin. That
            // includes the tab's address, which is the app's (flipping "Opens" back and forth unlocks it in the editor).
            return plan.Existing is { } same && same.MinGroupId == GroupFor(tab) && PointsAt(tab.Url, same) && KeepsApp(plan, request, same)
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
                request.UsePath
                    ? $"Tick the box that says you trust {tab.Name}: on HomePort's own address its pages run as part of HomePort."
                    : "This app can't have an address of its own yet, so it would share HomePort's address. Choose \"Use HomePort's address instead\" and confirm it. " + plan.NoSubdomains));
        }

        var options = services.GetRequiredService<HomePortOptions>();
        var created = plan.Existing is null;
        if (await CheckHostAsync(services, plan, request) is { } unreachable)
        {
            return (null, unreachable);
        }

        var settingsStore = services.GetRequiredService<SettingsStore>();
        // Only a new app needs the gate running; changing or removing one works with it off too, unless the editor's
        // "Turn on the built-in gate" box was ticked, which is honored either way.
        if (!plan.GateOn && (plan.Existing is null || request.TurnOnGate))
        {
            if (!request.TurnOnGate || !plan.CanTurnOnGate)
            {
                return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, plan.CanTurnOnGate
                    ? "HomePort doesn't answer for apps yet. Tick \"Let HomePort answer for its apps\" to give this tab its address."
                    : "HomePort doesn't answer for apps yet and has no home network set. Set that up on Admin > Gate first."));
            }

            var gate = await settingsStore.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            await settingsStore.SaveAsync(GateSettings.Section, gate);
            AdminAudit.Add(db, caller, time, "gate.proxy", $"Built-in gate on, {gate.LanNetworks.Count} LAN network(s) (from the tab editor)", via);
        }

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
                // HomePort's session cookie stays on HomePort's own host, so a subdomain signs in through the host-only
                // cookie handshake.
                HostOnlyCookie = plan.Prefix is null,
            };
            db.GatedApps.Add(row);
        }

        var notes = plan.Notes.ToList();
        if (plan.Moves)
        {
            notes.Add($"It moved from {Shown(row)}; that address no longer opens it.");
            row.Host = plan.Host!;
            row.PathPrefix = null;
            row.StripPathPrefix = false;
            row.HostOnlyCookie = true;
            await db.GateHandshakeCodes.Where(c => c.AppId == row.Id).ExecuteDeleteAsync();
        }

        if (request.Bar is { } bar)
        {
            row.InjectBar = bar != GateBarChoice.Off;
            if (bar != GateBarChoice.Off)
            {
                row.BarStyle = bar == GateBarChoice.TopBar ? GateBarStyle.TopBar : GateBarStyle.Pill;
            }
        }

        if (request.BarMakesRoom is { } makesRoom)
        {
            row.BarOverlapsPage = !makesRoom;
        }

        if (CanChooseSignIn(row) && request.AppSignsIn is { } appSignsIn)
        {
            row.Mode = appSignsIn ? GateMode.Open : GateMode.Gate;
        }

        // A stored secret only goes where it was saved for (GateHeaderRules.Moved): a new address starts without it.
        var clearsSecrets = !created && row.HeaderRules.Any(rule => rule.SecretKey is not null) &&
            GateHeaderRules.Moved(row.BackendUrl, row.AcceptAnyCertificate, plan.Backend!, row.AcceptAnyCertificate);
        if (clearsSecrets)
        {
            await GateHeaderRules.DropSecretsAsync(db, row.HeaderRules, []);
            var headers = GateHeaderRules.ForForm(row.HeaderRules);
            headers.Where(rule => rule.Secret).ToList().ForEach(rule => rule.Value = null);
            row.HeaderRules = headers;
            notes.Add("Its address changed, so the secret values in its header rules were cleared. Type them again on Admin > Gate.");
        }

        row.BackendUrl = plan.Backend!;
        row.MinGroupId = GroupFor(tab);
        row.AllowLocalBackend |= request.AllowLocalBackend;
        if (row.PathPrefix is not null)
        {
            row.StripPathPrefix = request.StripPrefix;
        }

        var trusted = row.PathPrefix is not null && !row.SameOriginConfirmed;
        row.SameOriginConfirmed |= row.PathPrefix is not null;
        var changed = created ? null : db.Entry(row).Properties.Where(p => p.IsModified)
            .Select(p => p.Metadata.Name == nameof(GatedApp.Mode) ? $"{p.Metadata.Name} ({p.OriginalValue} -> {p.CurrentValue})" : p.Metadata.Name).ToList();
        if (clearsSecrets)
        {
            changed!.Add(nameof(GatedApp.HeaderRules));
        }

        var opening = GateAdmin.Opening(db, row);
        if (await GateAdmin.ConfirmAsync(db, row, confirm, CancellationToken.None) is { } unconfirmed)
        {
            return (null, unconfirmed);
        }

        tab.Url = plan.Address;
        await db.SaveChangesAsync();
        if (created || changed!.Count > 0)
        {
            AdminAudit.Add(db, caller, time, created ? "gate.app.create" : "gate.app.update", Describe(row, tab, changed), via);
        }

        foreach (var (action, detail) in opening?.Entries ?? [])
        {
            AdminAudit.Add(db, caller, time, action, detail(row), via);
        }

        if (trusted)
        {
            AdminAudit.Add(db, caller, time, "gate.app.trust", $"{Describe(row, tab, null)}: trusted with HomePort sessions (path mode, shares HomePort's origin)", via);
        }

        await db.SaveChangesAsync();
        return (new AppAddressOutcome(created ? "Created" : "Updated", plan.Address, row.PathPrefix is not null, notes) { AppId = row.Id }, null);
    }

    // Saving asks for nothing new from the gate.
    private static bool KeepsApp(AppAddressPlan plan, AppAddressRequest request, GatedApp app) =>
        plan.Wanted && plan.Backend == app.BackendUrl && !plan.Moves && !ChangesBar(request, app) && !ChangesSignIn(request, app) &&
        (!request.AllowLocalBackend || app.AllowLocalBackend);

    /// <summary>Gated docking keeps a tab-owned gate and its public address, but still follows changes to who may open the tab.</summary>
    internal static async Task<(AppAddressOutcome? Outcome, AdminError? Error)> SyncGatedAsync(HomePortDb db, CurrentUser caller, TimeProvider time, Tab tab, string? via = null)
    {
        if (await db.GatedApps.FirstOrDefaultAsync(app => app.TabId == tab.Id) is not { } app || app.MinGroupId == GroupFor(tab))
        {
            return (null, null);
        }

        if (!IsAdmin(caller))
        {
            return (null, OnlyAdmins);
        }

        app.MinGroupId = GroupFor(tab);
        await db.SaveChangesAsync();
        AdminAudit.Add(db, caller, time, "gate.app.update", Describe(app, tab, [nameof(GatedApp.MinGroupId)]), via);
        await db.SaveChangesAsync();
        return (new AppAddressOutcome("Updated", tab.Url, false, []) { AppId = app.Id }, null);
    }

    /// <summary>
    /// A subdomain the app doesn't have yet must reach this HomePort: a name with a reverse proxy rule of its own goes
    /// elsewhere even when the wildcard works, and HomePort can't see those rules, so it asks that name. Run it before the
    /// save's transaction (the Tabs page does), since it's a round trip through the reverse proxy; the save itself only
    /// asks again for a host that wasn't checked. Returns why it can't be used, or null.
    /// </summary>
    public static async Task<AdminError?> CheckHostAsync(IServiceProvider services, AppAddressPlan plan, AppAddressRequest request)
    {
        if (plan is not { Wanted: true, Problem: null, Manual: null, Prefix: null, Host: { } host } || (plan.Existing is not null && !plan.Moves) ||
            request.CheckedHost == host || !Uri.TryCreate(services.GetRequiredService<HomePortOptions>().PublicUrl, UriKind.Absolute, out var portal))
        {
            return null;
        }

        var (reaches, detail) = await services.GetRequiredService<WildcardProbe>().TestHostAsync(host, portal, CancellationToken.None);
        if (!reaches)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                detail + (plan.Alternative is { } other ? $" Try {other}.{plan.Domain}, or another name." : " Try another name."));
        }

        request.CheckedHost = host;
        return null;
    }

    /// <summary>
    /// Before a tab is deleted (same transaction): its app address on the gate goes with it. That's a gate change, so a tab
    /// that has one takes an Admin; anyone else gets the error and nothing is removed. Returns whether an app was removed
    /// (reload the gate after the commit).
    /// </summary>
    public static async Task<(bool Removed, AdminError? Error)> RemoveForDeletedTabAsync(HomePortDb db, CurrentUser caller, TimeProvider time, Tab tab, string? via = null)
    {
        // One that somebody added on the Gate page stays there, but while nobody can tell whether the tab is docked through it, so does the tab.
        var serving = (await db.GatedApps.ToListAsync()).FindAll(app => Serves(app, tab));
        var apps = serving.FindAll(app => app.TabId == tab.Id);
        if (serving.Count == 0)
        {
            return (false, null);
        }

        if (apps.Count > 0 && !IsAdmin(caller))
        {
            return (false, new AdminError(StatusCodes.Status403Forbidden, "This tab has an app address on the gate, so only an Admin can delete it."));
        }

        if ((await Dock.DockApps.LoadAsync(db, new SettingsStore(db, time), CancellationToken.None)).StateOf(tab) == Dock.DockState.Unknown)
        {
            return (false, new AdminError(StatusCodes.Status409Conflict, Dock.DockApps.GateStays));
        }

        foreach (var app in apps)
        {
            await GateHeaderRules.DropSecretsAsync(db, app.HeaderRules, []);
            db.GatedApps.Remove(app);
            await db.GateHandshakeCodes.Where(c => c.AppId == app.Id).ExecuteDeleteAsync();
            AdminAudit.Add(db, caller, time, "gate.app.delete", Describe(app, tab, ["removed with its tab"]), via);
        }

        return (apps.Count > 0, null);
    }

    /// <summary>Whether a cookie set for <paramref name="cookieDomain"/> (<c>.example.com</c>) is sent to <paramref name="host"/>.</summary>
    internal static bool CookieReaches(string? cookieDomain, string host) =>
        cookieDomain?.Trim().TrimStart('.').ToLowerInvariant() is { Length: > 0 } domain && (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal));

    /// <summary>A full Admin, as every gate change needs: an API token scoped below admin never counts, whatever its level.</summary>
    public static bool IsAdmin(CurrentUser caller) => caller.GroupId == GroupLevels.Admin && !caller.IsScopedToken;

    /// <summary>
    /// For the Organizr-compatible tab routes, inside their transaction: a tab with an app address on the gate keeps it in
    /// step (<see cref="SyncAsync"/>: removed when the tab no longer opens in a window of its own, the group kept equal), and only
    /// an Admin may change how it opens or who sees it. Tabs without one are left as they are (the API never makes one).
    /// Returns whether the gate changed (reload it after the commit), or the error.
    /// </summary>
    public static async Task<(bool Changed, AdminError? Error)> SyncFromApiAsync(HomePortDb db, IServiceProvider services, CurrentUser caller, TimeProvider time, Tab tab, TabType was, string? via = null)
    {
        if (await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.TabId == tab.Id) is not { } app)
        {
            return (false, null);
        }

        // The API can't say where the app really runs, so it can't move such a tab's address either.
        if (tab.Type == TabType.NewWindow && !PointsAt(tab.Url, app))
        {
            return (false, new AdminError(StatusCodes.Status422UnprocessableEntity,
                "This tab's address is its app address on the gate. Change where it really runs in the tab editor."));
        }

        var (outcome, error) = await SyncAsync(db, services, caller, time, tab, new AppAddressRequest { StripPrefix = app.StripPathPrefix, OwnAddress = true },
            // The app keeps its server, and HomePort picks the address: nothing here for anybody to choose.
            (_, _) => Task.FromResult<AdminError?>(null), via, was);
        return (outcome is not null, error);
    }

    /// <summary>Whether the editor's bar choices differ from what <paramref name="app"/> has.</summary>
    private static bool ChangesBar(AppAddressRequest request, GatedApp app) =>
        (request.Bar is { } bar && bar != (!app.InjectBar ? GateBarChoice.Off : app.BarStyle == GateBarStyle.TopBar ? GateBarChoice.TopBar : GateBarChoice.Pill)) ||
        (request.BarMakesRoom is { } room && room == app.BarOverlapsPage);

    /// <summary>Whether the editor's "Let the app sign people in itself" differs from what <paramref name="app"/> has.</summary>
    private static bool ChangesSignIn(AppAddressRequest request, GatedApp app) =>
        CanChooseSignIn(app) && request.AppSignsIn is { } appSignsIn && appSignsIn != (app.Mode == GateMode.Open);

    /// <summary>
    /// Saving would make the tab's app public: "Let the app sign people in itself" is chosen for an app with a subdomain
    /// that has HomePort's sign-in now, or that's new. The tab editor asks before it (an API has no dialog, so it doesn't).
    /// </summary>
    public static bool MakesPublic(AppAddressPlan plan, AppAddressRequest request)
    {
        if (request.AppSignsIn != true || plan is not { Wanted: true, Manual: null, Problem: null })
        {
            return false;
        }

        // A new app starts with HomePort's sign-in; one that moves from a path to a subdomain keeps its mode.
        var prefix = plan.Existing is null || plan.Moves ? plan.Prefix : plan.Existing.PathPrefix;
        return prefix is null && (plan.Existing?.Mode ?? GateMode.Gate) == GateMode.Gate;
    }

    /// <summary>
    /// The tab editor offers "Let the app sign people in itself" for an app with a subdomain whose mode is HomePort's
    /// sign-in or none: the other modes (LAN, path rules) are set on Admin > Gate and left alone here. A path-mode app
    /// shares HomePort's address, so it always keeps HomePort's sign-in.
    /// </summary>
    public static bool CanChooseSignIn(GatedApp app) => app.PathPrefix is null && app.Mode is GateMode.Gate or GateMode.Open;

    /// <summary>The highest group the gate lets in for a tab: the tab's own, or anyone signed in for a guests' tab.</summary>
    public static int GroupFor(Tab tab) => Math.Clamp(tab.GroupId, GroupLevels.Admin, GroupLevels.AnySignedIn);

    public static string HostAddress(Uri portal, string host) =>
        portal.IsDefaultPort ? $"{portal.Scheme}://{host}/" : $"{portal.Scheme}://{host}:{portal.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}/";

    public static string PathAddress(Uri portal, string prefix) => $"{portal.GetLeftPart(UriPartial.Authority)}{prefix}/";

    /// <summary>
    /// The next free name after <paramref name="label"/>, counting on from its number (<c>jellyfin</c> gives
    /// <c>jellyfin-2</c>, <c>jellyfin-2</c> gives <c>jellyfin-3</c>), so following the offers never goes round in a
    /// circle between names that are all used elsewhere. Null past the last number.
    /// </summary>
    private static string? After(string label, Func<string, string> name, Func<string, bool> taken)
    {
        var (stem, number) = label.LastIndexOf('-') is > 0 and var dash &&
                             int.TryParse(label.AsSpan(dash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) &&
                             n is >= 2 and <= MaxSuffix
            ? (label[..dash], n)
            : (label, 1);
        for (var i = number + 1; i <= MaxSuffix; i++)
        {
            var suffix = "-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var candidate = name((stem.Length + suffix.Length > AppSlugs.MaxLength ? stem[..(AppSlugs.MaxLength - suffix.Length)].TrimEnd('-') : stem) + suffix);
            if (!taken(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>A subdomain's first label (<c>jellyfin</c> of <c>jellyfin.example.com</c> under <c>example.com</c>), or null.</summary>
    internal static string? Label(string host, string? domain) =>
        domain is not null && host.EndsWith("." + domain, StringComparison.Ordinal) && host[..^(domain.Length + 1)] is { Length: > 0 } label && !label.Contains('.')
            ? label
            : null;

    private static string SelfProxy(string host) =>
        $"Where it really runs is {host}, the address the app gets on the gate. Enter the app's own address, such as http://192.168.1.10:8096.";

    /// <summary>The tab's address as the portal uses it: <see cref="Tab.Url"/>, or the local one when that's empty.</summary>
    private static string? TabAddress(Tab tab) => (string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url)?.Trim();

    private static string Shown(GatedApp app) => app.Host + app.PathPrefix;

    /// <summary>The tab's address is the app's own (its host, or a path under its prefix).</summary>
    internal static bool PointsAt(string? url, GatedApp app) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && GateSettings.NormalizeHostName(uri.HostName()) == app.Host &&
        (app.PathPrefix is null || GatePathPrefix.IsUnder(uri.AbsolutePath, app.PathPrefix));

    /// <summary>
    /// Whether <paramref name="app"/> is what the gate has for <paramref name="tab"/>: the app made for it, or one for the host its address
    /// opens, whoever added that and on any port. One that's switched off counts too, since it's there again once it's on. For everything
    /// that asks whose app on the gate a tab goes through.
    /// </summary>
    internal static bool Serves(GatedApp app, Tab tab) => app.TabId == tab.Id ||
        (app.PathPrefix is null && Uri.TryCreate(tab.Url?.Trim(), UriKind.Absolute, out var uri) && GateSettings.NormalizeHostName(uri.HostName()) == GateSettings.NormalizeHostName(app.Host));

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
