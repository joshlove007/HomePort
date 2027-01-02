using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Portal;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.SelfService;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Connect;

/// <summary>What the admin chose on the Connect SHIP page.</summary>
/// <param name="ReplacesSignIn">They were told that sign-in with this SHIP works now and gets a new secret, and want that.</param>
/// <param name="DockOnly">Just the tab, for a SHIP that docks but can't be connected in one go.</param>
internal sealed record ConnectRequest(string? Address, bool People, bool FullApp, bool CookiesAccepted, bool ReplacesSignIn = false, bool DockOnly = false);

/// <summary>What is set up at a SHIP and can be undone by hand: following its people, its provider's name while it's on, and its docked tab.</summary>
internal sealed record ConnectUndo(bool People, string? Provider, string? Tab)
{
    public bool Any => People || Provider is not null || Tab is not null;
}

/// <summary>What HomePort knows about connecting to an address without asking anybody there.</summary>
internal sealed record ConnectLook(string? Ship, string? Problem)
{
    /// <summary>HomePort sign-ins that SHIP's address would get too, because of the cookie domain. They need their own tick.</summary>
    public IReadOnlyList<ReachingCookie> Cookies { get; init; } = [];

    /// <summary>Other providers that come back on with single sign-on.</summary>
    public IReadOnlyList<string> Resumes { get; init; } = [];

    /// <summary>People sign in with this SHIP already.</summary>
    public bool HasSignIn { get; init; }

    /// <summary>HomePort takes its people from this SHIP already, so its feed is always asked for.</summary>
    public bool Follows { get; init; }

    public bool Docked { get; init; }

    /// <summary>A tab that opens this SHIP in a window of its own. It stays, and a docked one comes next to it.</summary>
    public string? OtherTab { get; init; }

    public string ProviderId { get; init; } = OidcPresets.Ship;
}

/// <summary>
/// How a start went: SHIP's page to open, or why not. <see cref="Nothing"/>: all of it works already. <see cref="Replaces"/>:
/// sign-in works, and this would give it a new secret, so the admin says first that they want that. <see cref="CanDock"/>: the
/// manifest is fine but doesn't offer this, so only docking is left.
/// </summary>
internal sealed record ConnectStart(string? Url, AdminError? Error = null, string? Nothing = null, bool Replaces = false, bool CanDock = false);

/// <summary>
/// <b>Connect SHIP</b> (C29, docs/suite/connect-exchange.md in OwnWaters): docking, sign-in and people with one approval in
/// HomePort and one in SHIP. <see cref="StartAsync"/> opens SHIP's pairing page with what's asked for, <see cref="Accept"/>
/// takes what comes back, and the work after that (the exchange first) runs here on the server, whether or not the page is
/// still open. Who may do it and whether they're still an Admin is asked again at every step.
/// </summary>
internal sealed partial class ShipConnect(IServiceScopeFactory scopes, ShipConnectAttempts attempts, ShipExchange exchange, DockPairing pairing, HomePortOptions options, TimeProvider time, ILogger<ShipConnect> logger)
{
    public const string PagePath = "/admin/connect/ship";

    /// <summary>Where SHIP's own "Connect HomePort" leads (C29 §10).</summary>
    public const string FromShipPath = "/connect/ship";

    public const string StartAction = "oidc.connect-start";
    public const string ReturnAction = "oidc.connect-return";

    /// <summary>The return named another SHIP (it raises a security alert).</summary>
    public const string OtherShipAction = "oidc.connect-other-ship";
    public const string DoneAction = "oidc.connect-done";
    public const string RefusedAction = "oidc.connect-refused";

    /// <summary>SHIP says the code was used before (it raises a security alert).</summary>
    public const string ReusedAction = "oidc.connect-reused";
    public const string MismatchAction = "oidc.connect-mismatch";

    /// <summary>
    /// SHIP's sign-in details named SHIP after the exchange, and then another address or none (it raises the same security
    /// alert as <see cref="OtherShipAction"/>).
    /// </summary>
    public const string OtherIssuerAction = "oidc.connect-other-issuer";
    public const string ExpiredAction = "oidc.connect-expired";

    /// <summary>SHIP's id in its Dock manifest.</summary>
    public const string ShipAppId = "io.github.joshlove007.ship";

    public const string NotSupported =
        "This SHIP can't be connected in one go yet: it's an older version, or it runs without its broker. Update SHIP and try again. Until then you can dock it and set up sign-in by hand.";

    /// <summary>The same when SHIP is docked already, so there's no docking to offer.</summary>
    public const string NotSupportedDocked =
        "This SHIP can't be connected in one go yet: it's an older version, or it runs without its broker. Update SHIP and try again. Until then you can set up sign-in by hand. SHIP is docked already.";

    /// <summary>How long a code lives at most.</summary>
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan UnreachableWait = TimeSpan.FromSeconds(5);

    private const string AddressChangedCode = "connect.address-changed";

    private const string ByHand = "You can still dock SHIP under Tabs and set up sign-in by hand.";

    /// <summary>
    /// SHIP's address from what somebody typed or a link carried: an https origin and nothing else, or null. A typed one may
    /// leave out https://.
    /// </summary>
    public static string? AddressOf(string? text, bool typed)
    {
        text = text?.Trim() ?? string.Empty;
        if (typed && text.Length > 0 && !text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        return text.Length is > 0 and <= 300 && !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '@' or '?' or '#') &&
               Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0
            ? DockRules.Origin(uri)
            : null;
    }

    /// <summary>What stands in the way, and what to say first. Contacts nothing.</summary>
    /// <param name="current">HomePort's address in the admin's browser.</param>
    public async Task<ConnectLook> LookAsync(string? address, Uri current, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await LookAsync(scope.ServiceProvider, address, current, cancellationToken);
    }

    private async Task<ConnectLook> LookAsync(IServiceProvider services, string? address, Uri current, CancellationToken cancellationToken)
    {
        if (AddressOf(address, typed: true) is not { } ship)
        {
            return new(null, "Enter SHIP's own https address, for example https://ship.example.com, with nothing after it.");
        }

        if (await UnreadableAsync(services, cancellationToken) is { } unreadable)
        {
            return new(ship, unreadable);
        }

        var host = DockConnect.HostFor(options, current);
        var app = new Uri(ship);
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        IReadOnlyList<string> addresses = [.. await ShipSignIn.AddressesAsync(db, store, cancellationToken), ship];
        var directory = await ShipMode.StoredAsync(store, cancellationToken);
        var found = ShipSignIn.Find(config, addresses);
        var providerId = found is not null && OriginOf(found, config) == ship ? found.Id : OidcPresets.Ship;
        var look = new ConnectLook(ship, null)
        {
            ProviderId = providerId,
            HasSignIn = config.IsUsable(providerId) && OriginOf(OidcPresets.Find(providerId)!, config) == ship,
            Follows = directory.On && directory.Issuer == ship,
            Docked = await DockedAsync(db, store, ship, cancellationToken) is not null,
            Resumes = config.Global.Enabled ? [] : [.. OidcPresets.All.Where(p => p.Id != providerId && config.GetProvider(p.Id).Enabled).Select(p => p.NameFor(config.GetProvider(p.Id)))],
            OtherTab = await OtherTabAsync(db, ship, cancellationToken),
            Cookies = [.. (await DockSites.ReachingCookiesAsync(services, app.HostName(), cancellationToken)).Where(c => c.SignIn)],
        };
        var problem = DockRules.Origin(current) != DockRules.Origin(host)
                ? $"You're using HomePort at {DockRules.Origin(current)}, but its public address is {DockRules.Origin(host)}. Open HomePort there to connect SHIP, so SHIP sends you back to the same place."
            : await DockSites.RefusalAsync(services, app, host, cancellationToken) ?? SiteProblem(app, host)
            ?? ((await DockGate.ReadAsync(services, app, host, cancellationToken)).Gated ? "HomePort's own gate serves SHIP's address, and SHIP can't be docked through a gate. Take it off the gate first." : null)
            ?? (Paths(options, host, providerId) is null ? "HomePort's sign-in runs at another address than this page, so SHIP can't be connected from here. Check HomePort's public address." : null)
            ?? (Other(config, directory, addresses, ship, providerId) is { } other ? OtherConnected(other) : null);
        return look with { Problem = problem };
    }

    /// <summary>
    /// Why nothing may be connected while settings it goes by, or would write, can't be read; or null. What stands in for them looks as
    /// if nothing were set up yet, and another SHIP may be in there.
    /// </summary>
    private static async Task<string?> UnreadableAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        const string Repair = "Open Admin > Single sign-on, check everything on the page that says so and save it, or restore a backup from before. Then connect SHIP.";
        const string Restore = "Restore a backup from before, then connect SHIP.";
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        if (config.Global.Damaged)
        {
            return Words("the single sign-on settings", Repair);
        }

        if (OidcPresets.All.FirstOrDefault(p => config.GetProvider(p.Id).Damaged) is { } preset)
        {
            return Words($"the single sign-on settings for {preset.DefaultName}", Repair);
        }

        if (!await ReadsAsync(() => ShipMode.StoredAsync(store, cancellationToken)))
        {
            return Words("what's saved about following SHIP", Restore);
        }

        if (await TabsUnreadableAsync(store, cancellationToken) is { } tabs)
        {
            return Words(tabs, Restore);
        }

        if (!await ReadsAsync(() => store.GetAsync<GateSettings>(GateSettings.Section, cancellationToken)))
        {
            return Words("the gate's settings", Restore);
        }

        // These don't throw: what stands in for them has no password portal, and that may be the one place that says a provider is a SHIP.
        if ((await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken)).Damaged)
        {
            return Words("the settings for recovery and sign-up",
                "Open Admin > Recovery & sign-up, check everything on the page that says so and save it, or restore a backup from before. Then connect SHIP.");
        }

        return await ReadsAsync(() => ShipSignIn.AddressesAsync(services.GetRequiredService<HomePortDb>(), store, cancellationToken)) ? null
            : Words("the settings that say where SHIP is", Restore);

        static string Words(string what, string next) => $"HomePort can't read {what} right now, so it doesn't change anything. {next}";
    }

    /// <summary>Which of the settings that docking and removing a tab write to can't be read, or null.</summary>
    private static async Task<string?> TabsUnreadableAsync(SettingsStore store, CancellationToken cancellationToken) =>
        !await ReadsAsync(() => DockApps.LoadAsync(store, cancellationToken), docked => docked.Apps is { } apps && apps.Values.All(a => a?.Origin is not null)) ? "which apps are docked"
        : !await ReadsAsync(() => TabFrameHints.LoadAsync(store, cancellationToken), hints => hints.Blocked is not null) ? "which tabs can't be shown inside HomePort"
        : null;

    private static async Task<bool> ReadsAsync<T>(Func<Task<T>> read, Func<T, bool>? whole = null)
    {
        try
        {
            var settings = await read();
            return whole?.Invoke(settings) != false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<string?> UnreadableAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        return await UnreadableAsync(scope.ServiceProvider, CancellationToken.None);
    }

    private string? SiteProblem(Uri ship, Uri host) =>
        DockSites.ForDocking(ship, host, PublicSuffixList.Date, DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime)) switch
        {
            DockSite.Same => null,
            DockSite.NotHttps => "HomePort itself needs an https address before SHIP can be connected.",
            DockSite.Unknown => "HomePort's list of shared domain names is out of date, so it can't tell whether the two addresses belong together. Updating HomePort brings a new list. " + ByHand,
            _ => "HomePort and SHIP aren't on the same site. Connecting them needs two names under a domain of your own, for example https://home.example.com and https://ship.example.com. " + ByHand,
        };

    private static string OtherConnected(string other) => $"HomePort is connected to another SHIP already: {other}. It can only use one, so turn that one's sign-in and people off first.";

    /// <summary>The address of another SHIP that's set up for sign-in or people, or null (C29 §8: one SHIP at a time).</summary>
    private static string? Other(OidcConfig config, ShipDirectorySettings directory, IReadOnlyList<string> addresses, string ship, string providerId)
    {
        foreach (var preset in OidcPresets.All)
        {
            var provider = config.GetProvider(preset.Id);
            // The provider Connect would write to counts too when it's off, unless it's SHIP's own: then it's something else's settings.
            if (!(provider.Enabled || (preset.Id == providerId && preset.Id != OidcPresets.Ship)) || preset.DiscoveryUrlFor(provider) is not { } discovery)
            {
                continue;
            }

            var isShip = preset.Id == OidcPresets.Ship || preset.Id == providerId ||
                         (!preset.IsEntra && preset.Id != "google" && ShipSignIn.PointsAtShip(provider, discovery, addresses));
            if (isShip && ShipSignIn.Origin(discovery) is { } origin && origin != ship)
            {
                return origin;
            }
        }

        return directory is { On: true, Issuer: { Length: > 0 } issuer } && issuer != ship ? issuer : null;
    }

    private static string? OriginOf(OidcPreset preset, OidcConfig config) =>
        preset.DiscoveryUrlFor(config.GetProvider(preset.Id)) is { } discovery ? ShipSignIn.Origin(discovery) : null;

    /// <summary>The three addresses HomePort's own sign-in uses, when they're on <paramref name="host"/> and SHIP can take their paths (C29 §3).</summary>
    private static (string RedirectUri, string SignedOut, string Logout)? Paths(HomePortOptions options, Uri host, string providerId)
    {
        var origin = DockRules.Origin(host);
        var root = string.IsNullOrWhiteSpace(options.PublicUrl) ? origin : options.PublicUrl.Trim().TrimEnd('/');
        var (redirect, signedOut, logout) = (OidcFlow.RedirectUri(root, providerId), OidcLogout.SignedOutUrl(root), root + OidcLogout.BackChannelPath(providerId));
        return new[] { redirect, signedOut, logout }.All(url => url.StartsWith(origin + "/", StringComparison.Ordinal) && ConnectPath().IsMatch(url[origin.Length..]) &&
                                                                !url[origin.Length..].Split('/').Any(part => part is "." or ".."))
            ? (redirect, signedOut, logout)
            : null;
    }

    /// <summary>The tab SHIP is docked in, or null.</summary>
    private static async Task<(Tab Tab, DockApp Dock)?> DockedAsync(HomePortDb db, SettingsStore store, string ship, CancellationToken cancellationToken)
    {
        var apps = (await DockApps.LoadAsync(store, cancellationToken)).Apps.Where(a => a.Value.Origin == ship).ToDictionary();
        var ids = apps.Keys.ToList();
        return (await db.Tabs.AsNoTracking().Where(t => ids.Contains(t.Id)).OrderBy(t => t.Id).ToListAsync(cancellationToken))
            .Where(t => DockApps.Applies(t, apps[t.Id])).Select(t => ((Tab, DockApp)?)(t, apps[t.Id])).FirstOrDefault();
    }

    /// <summary>
    /// <b>Continue to SHIP</b>: the admin confirms it's them, and only then HomePort asks SHIP anything. It works out what's
    /// missing, asks for exactly that, and returns SHIP's page to open at the top level.
    /// </summary>
    public async Task<ConnectStart> StartAsync(CurrentUser caller, Uri current, ConnectRequest request, Confirmation confirmation, CancellationToken cancellationToken)
    {
        if (!await OidcAdminActions.IsAdminAsync(scopes, caller, cancellationToken))
        {
            return Refused("Only Admins can connect SHIP.", StatusCodes.Status403Forbidden);
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var look = await LookAsync(services, request.Address, current, cancellationToken);
        if (look.Problem is not null || look.Ship is not { } ship)
        {
            return Refused(look.Problem!);
        }

        if (look.Cookies.Count > 0 && !request.CookiesAccepted)
        {
            return Refused("Tick the box accepting that SHIP receives HomePort's sign-in first.");
        }

        var call = AdminCall.ForPage(services, caller) with { Confirmation = confirmation };
        // The stricter one first: what passed for it passes for the other.
        var confirms = await StepUp.SettingsAsync(services, cancellationToken);
        foreach (var group in new[] { ConfirmGroup.SignIn, ConfirmGroup.Apps }.OrderByDescending(confirms.ChoiceFor))
        {
            if (await call.ConfirmAsync(group, cancellationToken) is { } unconfirmed)
            {
                return new(null, unconfirmed);
            }
        }

        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == caller.Id).Select(u => u.SecurityStamp).SingleAsync(cancellationToken);
        var host = DockConnect.HostFor(options, current);
        var manifest = await DockConnect.FindAsync(services, caller, ship, host, cancellationToken);
        if (manifest.Value is not { } app)
        {
            return Refused(manifest.Error!);
        }

        // The page can be opened with any address, and the manifest only says what the app at it is (Dock's id). Everything after this
        // goes by this manifest, so nothing else is asked or docked from here.
        if (app.Id != ShipAppId)
        {
            return Refused($"The app at {ship} isn't a SHIP, so HomePort can't connect it here. Check the address. Any other app is docked under Tabs.");
        }

        // The manifest says whether this SHIP has the exchange (C29 §2), and nothing else does.
        var docks = app.Origin == ship && app.PairingPath is not null;
        var docked = await DockedAsync(db, store, ship, cancellationToken);
        if (!docks || !(app.Connects || request.DockOnly))
        {
            return Refused(docked is null ? NotSupported : NotSupportedDocked) with { CanDock = docks && docked is null };
        }

        var people = !request.DockOnly && (request.People || look.Follows);
        var (signInWorks, peopleWork, unclear) = look.HasSignIn && !request.DockOnly ? await WorksAsync(services, caller, ship, cancellationToken) : default;
        if (unclear is not null)
        {
            return Refused(unclear);
        }

        var asksSignIn = !request.DockOnly && (!signInWorks || (people && !peopleWork));
        if (!asksSignIn && docked is not null)
        {
            return new(null, Nothing: request.DockOnly ? $"SHIP is docked already, as the tab “{docked.Value.Tab.Name}”. HomePort didn't look at anything else."
                : $"There's nothing to do: SHIP is docked and single sign-on with it is on{(people ? ", and HomePort can read its people" : null)}. The detailed settings are under Tabs and Single sign-on.");
        }

        if (asksSignIn && signInWorks && !request.ReplacesSignIn)
        {
            return new(null, Replaces: true);
        }

        var draft = docked?.Tab ?? await DraftAsync(services, app, ship, host, cancellationToken);
        var asks = Asks(app, docked?.Dock, host) with { WeakerIsolationAccepted = request.CookiesAccepted };
        // On again-approving the wish would say nothing new: SHIP starts from what its admin chose before.
        var fullApp = request.FullApp && docked is null;
        var (redirect, signedOut, logout) = Paths(options, host, look.ProviderId)!.Value;
        var (url, error) = await DockConnect.StartAsync(services, caller, host, app, asks, draft, confirmation, cancellationToken, state =>
        {
            var verifier = asksSignIn ? ShipConnectAttempts.NewVerifier() : null;
            attempts.Add(new ShipConnectAttempt
            {
                Id = ShipConnectAttempts.NewId(),
                Admin = caller,
                Ship = ship,
                Host = host,
                State = state,
                Created = time.GetUtcNow().UtcDateTime,
                TabName = draft.Name.Trim(),
                WasDocked = docked is not null,
                AsksSignIn = asksSignIn,
                AsksPeople = asksSignIn && people,
                SignInWorked = signInWorks,
                KeepsSignIn = signInWorks && !asksSignIn,
                KeepsPeople = people && peopleWork && !asksSignIn,
                PeopleShared = people && peopleWork && !asksSignIn,
                AsksFullApp = fullApp,
                ProviderId = look.ProviderId,
                RedirectUri = redirect,
                SignedOutUri = signedOut,
                LogoutUri = logout,
                Stamp = stamp,
                HadSignIn = look.HasSignIn,
                Verifier = verifier,
            });
            return Extra(host, draft.Name.Trim(), fullApp, verifier, people, redirect, signedOut, logout);
        });
        if (url is null)
        {
            return Refused(error!);
        }

        Audit(db, caller, StartAction, $"Asked {ship} for {(asksSignIn ? people ? "docking, sign-in and people" : "docking and sign-in" : "docking")}{(fullApp ? ", with everything inside HomePort" : null)}");
        await db.SaveChangesAsync(cancellationToken);
        return new(url);
    }

    private static ConnectStart Refused(string message, int status = StatusCodes.Status409Conflict) => new(null, new AdminError(status, message));

    /// <summary>What goes along with the Dock pairing: Dock 1.7's wish and tab path, and C29 §3.</summary>
    private static List<(string Name, string Value)> Extra(Uri host, string tab, bool fullApp, string? verifier, bool people, string redirect, string signedOut, string logout)
    {
        var extra = new List<(string, string)>();
        if (fullApp)
        {
            extra.Add(("fullApp", "1"));
        }

        if (TabReference(tab) is { } reference)
        {
            extra.Add(("host_tab", reference));
        }

        if (verifier is not null)
        {
            var origin = DockRules.Origin(host).Length;
            extra.AddRange(
            [
                ("connect_version", "1"),
                ("connect_want", people ? "sign-in people" : "sign-in"),
                ("connect_challenge", ShipConnectAttempts.Challenge(verifier)),
                ("connect_callback", redirect[origin..]),
                ("connect_signed_out", signedOut[origin..]),
                ("connect_logout", logout[origin..]),
            ]);
        }

        return extra;
    }

    /// <summary>The docked tab's own path as Dock §9.1 allows it, or null when its name doesn't fit that.</summary>
    internal static string? TabReference(string name)
    {
        var path = TabLink.Href(name);
        return path.Length <= 256 && !path.Contains("//", StringComparison.Ordinal) && !path.Contains("%5C", StringComparison.OrdinalIgnoreCase) && !EncodedControl().IsMatch(path) ? path : null;
    }

    /// <summary>
    /// Whether SHIP sign-in and its people work now, asked with the secret HomePort has. One that works isn't replaced for
    /// nothing, and not knowing is never "it doesn't".
    /// </summary>
    private async Task<(bool SignIn, bool People, string? Unclear)> WorksAsync(IServiceProvider services, CurrentUser caller, string ship, CancellationToken cancellationToken)
    {
        // The same lookup as LookAsync, or a working sign-in under another provider's name would count as none.
        var (snapshot, issuer, problem, failure) = await ShipDirectoryAdmin.ReadShipAsync(scopes, caller, cancellationToken, ship);
        if (issuer is not null && issuer != ship)
        {
            return (false, false, $"HomePort reads {issuer} at the moment, so it couldn't tell whether sign-in with this SHIP works. Nothing was changed.");
        }

        return snapshot is not null ? (true, true, null)
            : failure switch
            {
                ShipFeedFailure.ClientRefused => (false, false, null),
                // Nothing to ask with. Only a public client signs people in without a secret: any other has none stored, or one (or a
                // file) HomePort can't read, and SHIP refuses it.
                null when !await IsPublicAsync() => (false, false, null),
                // NotShared is also what SHIP says
                // while its provider is off, and then nobody can sign in either.
                null or ShipFeedFailure.NotShared => (await ShipSignIn.CheckAsync(services.GetRequiredService<OidcHttp>(), ship, cancellationToken, ShipConnectDiscovery.Reader(services)) is null, false, null),
                _ => (false, false, $"HomePort couldn't tell whether SHIP sign-in works now, so nothing was changed. {problem}"),
            };

        async Task<bool> IsPublicAsync()
        {
            var store = services.GetRequiredService<SettingsStore>();
            var config = await OidcConfig.LoadAsync(store, cancellationToken);
            return ShipSignIn.Find(config, [.. await ShipSignIn.AddressesAsync(services.GetRequiredService<HomePortDb>(), store, cancellationToken), ship]) is { } preset &&
                config.GetProvider(preset.Id).IsPublicClient;
        }
    }

    private static bool Shows(Tab tab, string ship) => Uri.TryCreate(tab.Url?.Trim(), UriKind.Absolute, out var url) && DockRules.Origin(url) == ship;

    /// <summary>The name of a tab that opens SHIP outside HomePort, when no tab shows it inside: a second one is added then.</summary>
    private static async Task<string?> OtherTabAsync(HomePortDb db, string ship, CancellationToken cancellationToken)
    {
        var tabs = (await db.Tabs.AsNoTracking().OrderBy(t => t.Id).ToListAsync(cancellationToken)).Where(t => Shows(t, ship)).ToList();
        return tabs.Exists(t => t.Type == TabType.Iframe) ? null : tabs.FirstOrDefault()?.Name;
    }

    /// <summary>The tab to dock SHIP in: one that shows it already, else a new one.</summary>
    private static async Task<Tab> DraftAsync(IServiceProvider services, DockManifest app, string ship, Uri host, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var tabs = await db.Tabs.AsNoTracking().OrderBy(t => t.Id).ToListAsync(cancellationToken);
        if (tabs.FirstOrDefault(t => t.Type == TabType.Iframe && Shows(t, ship)) is { } shown)
        {
            return shown;
        }

        var name = app.Name.Length > TabRules.NameLimit - 3 ? app.Name[..(TabRules.NameLimit - 3)].Trim() : app.Name;
        var free = name;
        for (var i = 2; tabs.Any(t => t.Name.Equals(free, StringComparison.OrdinalIgnoreCase)); i++)
        {
            free = $"{name} {i.ToString(CultureInfo.InvariantCulture)}";
        }

        return new Tab
        {
            Name = free,
            Type = TabType.Iframe,
            Enabled = true,
            GroupId = GroupLevels.User,
            Image = await DockConnect.CopyIconAsync(services, app, host, cancellationToken) ?? (DashboardIcons.Suggest(free) is { } logo ? IconFiles.DashboardIconsPrefix + logo : TabIcon.FallbackUrl),
        };
    }

    /// <summary>
    /// What the docking asks for, as the tab's editor would: for a new one everything but search, which sends what people type
    /// to the app (protocol §12.4); for a docked one what it has.
    /// </summary>
    private static DockRequest Asks(DockManifest app, DockApp? docked, Uri host)
    {
        bool Has(string? granted, string token) => docked is null || DockRules.Tokens(granted).Contains(token);
        var surfaces = app.Capabilities.Contains("surfaces")
            ? DockGrants.Known(app.Surfaces.Select(s => s.Name), DockGrants.Surfaces).Where(token => Has(docked?.Surfaces, token)).ToList()
            : [];
        return new(
            [.. DockGrants.Known(app.Capabilities, DockGrants.Capabilities).Where(token => token switch
            {
                "surfaces" => surfaces.Count > 0,
                "search" => docked is not null && Has(docked.Grants, token),
                "status" => Has(docked?.Grants, token) && DockStatus.Possible(app, host),
                _ => Has(docked?.Grants, token),
            })],
            [.. DockGrants.Known(app.Permissions, DockGrants.Permissions).Where(token => Has(docked?.Permissions, token))],
            [.. DockGrants.Known(app.Sandbox, DockGrants.Sandbox).Where(token => Has(docked?.Sandbox, token))],
            WeakerIsolationAccepted: false)
        {
            Surfaces = surfaces,
        };
    }

    /// <summary>
    /// Takes SHIP's return for one of <paramref name="caller"/>'s attempts and starts the work right away, because the code is
    /// short-lived. Only the first return counts. Null when the <c>state</c> isn't one of theirs: then it's an ordinary pairing.
    /// </summary>
    public ShipConnectAttempt? Accept(string? state, CurrentUser caller, ConnectReturn values)
    {
        if (attempts.FindByState(state, caller) is not { } attempt)
        {
            return null;
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (attempt.Take(values, now))
        {
            // Held for docking from here: sign-in comes first and may take longer than what's left of the 10 minutes.
            attempt.Late = now - attempt.Created > DockPairing.Lifetime || !pairing.Answered(state, caller);
            Run(attempt);
        }

        return attempt;
    }

    /// <summary>Does what's left of an attempt, in the background. Nothing happens while it's being done already.</summary>
    public void Run(ShipConnectAttempt attempt)
    {
        if (attempt.Return is null || (attempts.IsOld(attempt) && attempts.Expire(attempt)) || !attempt.TryBegin())
        {
            return;
        }

        if (!attempt.Sorted)
        {
            // Before anything that can fail, so there's always something to see.
            attempt[ConnectPart.Docking] = new(ConnectState.Waiting);
            if (attempt.AsksSignIn)
            {
                attempt[ConnectPart.SignIn] = new(ConnectState.Waiting);
            }
            else if (attempt.KeepsSignIn)
            {
                attempt[ConnectPart.SignIn] = new(ConnectState.Done, "“Sign in with SHIP” was on when you started, and HomePort left it as it is.");
            }

            if (attempt.AsksPeople || attempt.KeepsPeople)
            {
                attempt[ConnectPart.People] = new(ConnectState.Waiting);
            }
        }

        // Without the request it came from: that's over before this is.
        using (ExecutionContext.SuppressFlow())
        {
            attempt.Work = Task.Run(async () =>
            {
                try
                {
                    await WorkAsync(attempt);
                }
                catch (Exception exception)
                {
                    // Only the kind: a message could quote what was being read.
                    LogFailed(logger, exception.GetType().Name);
                    Failed(attempt);
                }
                finally
                {
                    attempt.Finish();
                }
            });
        }
    }

    /// <summary>
    /// The admin confirms once more that it's them, after their account changed while HomePort already had SHIP's new secret. Then
    /// it's tried again with that one, so nobody has to ask SHIP.
    /// </summary>
    public async Task<AdminError?> ConfirmAgainAsync(CurrentUser caller, string attemptId, Confirmation confirmation, CancellationToken cancellationToken)
    {
        if (attempts.Find(attemptId, caller) is not { } attempt || !await OidcAdminActions.IsAdminAsync(scopes, caller, cancellationToken))
        {
            return new(StatusCodes.Status403Forbidden, OidcAdminActions.NotAllowed);
        }

        await using var scope = scopes.CreateAsyncScope();
        // Read before they confirm: a change after that asks again.
        var stamp = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Users.AsNoTracking().Where(u => u.Id == caller.Id).Select(u => u.SecurityStamp).SingleAsync(cancellationToken);
        if (await (AdminCall.ForPage(scope.ServiceProvider, caller) with { Confirmation = confirmation }).ConfirmAsync(ConfirmGroup.SignIn, cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        attempt.Stamp = stamp;
        Run(attempt);
        return null;
    }

    // An error nobody thought of. A code that may have gone out isn't sent again.
    private static void Failed(ShipConnectAttempt attempt)
    {
        if (attempt.Ended is not null)
        {
            return;
        }

        // SHIP may have answered, and nothing is left of it: that's a lost answer (C29 §7). With the registration still here, only
        // HomePort's own part is done again, and the docking goes on waiting for it.
        if (attempt is { Sent: true, Outcome: null, Registration: null })
        {
            attempt.Outcome = ConnectOutcome.Lost;
        }

        var again = attempt.Registration is not null || (!attempt.Sent && (!attempt.Sorted || attempt.Code is not null));
        foreach (var part in Enum.GetValues<ConnectPart>().Where(p => attempt[p].State is ConnectState.Working or ConnectState.Waiting))
        {
            attempt[part] = new(ConnectState.Problem, "Something went wrong in HomePort." + (part == ConnectPart.SignIn ? attempt.OldSecret : null),
                part != ConnectPart.SignIn || again ? ConnectNext.TryAgain : ConnectNext.NewAllow);
        }

        if (!again)
        {
            attempt.Forget();
        }
    }

    private async Task WorkAsync(ShipConnectAttempt attempt)
    {
        if (!attempt.Sorted)
        {
            await SortAsync(attempt);
            attempt.SortedOut();
        }

        if (attempt.Ended is null && AddressChanged(attempt))
        {
            await EndAddressChangedAsync(attempt);
        }

        if (attempt.Ended is null && (attempt.Code is not null || attempt.Registration is not null))
        {
            await SignInAsync(attempt);
        }

        // The tab is saved only after an outcome that keeps it (C29 §6), never because nothing spoke against it.
        if (attempt.Ended is null && attempt[ConnectPart.Docking].State != ConnectState.Done)
        {
            if (attempt.Outcome is not null)
            {
                await DockAsync(attempt);
            }
            else if (attempt.Registration is not null)
            {
                // It still has to be checked against SHIP's discovery document, which may end the attempt too (§5).
                attempt[ConnectPart.Docking] = new(ConnectState.Waiting, "The tab comes once HomePort could check SHIP's sign-in details.");
            }
            else
            {
                throw new System.Diagnostics.UnreachableException();
            }
        }

        if (attempt.Ended is null && (attempt.AsksPeople || attempt.KeepsPeople) && attempt[ConnectPart.People].State != ConnectState.Done)
        {
            await PeopleAsync(attempt);
        }

        if (attempt is { Ended: null, CountAgain: { Count: > 0 } mappings } && mappings.All(m => m is { People: null, Unknown: null }))
        {
            await WhoCountsAgainAsync(attempt, mappings);
        }
    }

    /// <summary>Who the mappings that count again raise, as far as HomePort can tell. They count either way.</summary>
    private async Task WhoCountsAgainAsync(ShipConnectAttempt attempt, IReadOnlyList<HeldMapping> mappings)
    {
        attempt.CountAgain = await HeldMappings.WithPeopleAsync(scopes, attempt.Admin, attempt.ProviderId, mappings, CancellationToken.None);
        foreach (var mapping in attempt.CountAgain.Where(m => m.People is not null))
        {
            await AuditAsync(attempt, OidcAdminActions.AdminGroupsAction, $"{attempt.ProviderId}: in \"{DockRules.Text(mapping.Group, 300)}\", which counts again: {HeldMappings.Audited(mapping.People!)}");
        }
    }

    /// <summary>What the return says, before anything is done with it: whose it is comes first (C29 §4).</summary>
    private async Task SortAsync(ShipConnectAttempt attempt)
    {
        var values = attempt.Return!;
        var named = values.ConnectResult.Count == 1 ? values.ConnectResult[0] : null;
        await AuditAsync(attempt, ReturnAction, $"{attempt.Ship} answered {Said(values.Result)}" + (attempt.AsksSignIn ? $", sign-in {(values.ConnectResult.Count > 1 ? "twice" : Said(named))}" : null));
        if (attempt.Late)
        {
            await EndAsync(attempt, "This took longer than 10 minutes, so it has expired. Nothing was changed.");
            await AuditAsync(attempt, ExpiredAction, $"The answer from {attempt.Ship} came after more than 10 minutes{(values.Code.Count > 0 ? ", so its approval wasn't used" : null)}");
            return;
        }

        if (values.Result != "allowed")
        {
            await EndAsync(attempt, values.Result == "denied" ? "SHIP's admin said no. Nothing was changed." : "SHIP couldn't finish this. Nothing was changed.");
            return;
        }

        if (!attempt.AsksSignIn)
        {
            attempt.Outcome = ConnectOutcome.NoExchange;
            return;
        }

        if (values.ConnectResult.Contains("allowed") && (values.Issuer.Count != 1 || values.Issuer[0] != attempt.Ship))
        {
            var other = values.Issuer.Count == 0 ? "no address" : string.Join(" and ", values.Issuer.Take(3).Select(Said));
            await EndUnsafeAsync(attempt, UnsafeAnswer.OtherShip, other);
            return;
        }

        if (named == "allowed" && values.Code.Count == 1 && Code().IsMatch(values.Code[0]))
        {
            attempt.Code = values.Code[0];
            return;
        }

        attempt.Outcome = ConnectOutcome.NoExchange;
        attempt.Forget();
        attempt[ConnectPart.SignIn] = (values.ConnectResult.Count, named) switch
        {
            (0, _) => new(ConnectState.LeftOut, "Update SHIP to connect sign-in and people."),
            (_, "declined") => new(ConnectState.LeftOut, "SHIP's admin left sign-in and people out.", ConnectNext.NewAllow),
            (_, "no-broker") => new(ConnectState.LeftOut, "Sign-in and people need the SHIP broker."),
            (_, "other-site") => new(ConnectState.LeftOut, "SHIP says the two addresses aren't on the same site."),
            (_, "wrong-address") => new(ConnectState.LeftOut, "Use the address SHIP shows in its settings."),
            (_, "unsupported") => new(ConnectState.LeftOut, "Update SHIP or HomePort: the two versions don't fit."),
            _ => new(ConnectState.Problem, "SHIP couldn't set up sign-in.", ConnectNext.NewAllow),
        };
    }

    // The word as it came, for the audit log: somebody else may have written it.
    private static string Said(string? value) => DockRules.Text(value, 200) is { } text ? $"\"{text}\"" : value is null ? "nothing" : "something unreadable";

    private Task EndAsync(ShipConnectAttempt attempt, string why)
    {
        attempt.End(why);
        pairing.GiveUp(attempt.State, attempt.Admin, keep: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The only answers of SHIP that end the whole attempt (C29 §6): nothing of it is saved, docking included, and a tab
    /// docked before stays. Docking goes on only after one of <see cref="ConnectOutcome"/>.
    /// </summary>
    private enum UnsafeAnswer
    {
        /// <summary>The return names another SHIP than the one that was asked (§4).</summary>
        OtherShip,

        /// <summary>
        /// A <c>200</c> to the exchange that isn't what was asked for, a <c>200</c> or <c>400</c> that came complete but can't be read in
        /// full, or a discovery document with another issuer (§5, §6).
        /// </summary>
        Mismatch,

        /// <summary>
        /// The discovery document names another issuer now, or none, after it named the right one. The docking was kept on that
        /// word, and stays as a plain pairing.
        /// </summary>
        OtherIssuer,

        /// <summary>Somebody used the code before (§7).</summary>
        AlreadyUsed,
    }

    private async Task EndUnsafeAsync(ShipConnectAttempt attempt, UnsafeAnswer answer, string? detail)
    {
        var docked = attempt[ConnectPart.Docking].State == ConnectState.Done;
        var (action, audit, text) = answer switch
        {
            UnsafeAnswer.OtherShip => (OtherShipAction, $"Asked {attempt.Ship}, and the answer names {detail}. Nothing was sent or saved",
                "The answer came from another SHIP. HomePort sent it nothing and saved nothing. Check the address, then start again."),
            UnsafeAnswer.Mismatch => (MismatchAction, $"{attempt.Ship}: {detail}. Nothing was connected",
                (detail == ShipExchange.Unreadable ? "HomePort couldn't read all of SHIP's answer, so it" : "SHIP's answer didn't match what HomePort asked for, so HomePort") + $" connected nothing. {Kept()}Check SHIP's address and its settings, then start again."),
            UnsafeAnswer.OtherIssuer => (OtherIssuerAction, $"{attempt.Ship}: its sign-in details named it first, and then another address or none. Sign-in wasn't set up{(docked ? $", and the tab {attempt.TabName} stays docked" : null)}",
                $"SHIP's sign-in details name another address now, or none, so HomePort threw the secret away and didn't set up sign-in. {KeptDocked()}Check SHIP's address and its settings, then start again."),
            _ => (ReusedAction, $"{attempt.Ship}: {detail}. Nothing was connected",
                "SHIP says this approval was used before, so somebody else may have had it. SHIP ended the secret it gave, and HomePort connected nothing. " +
                $"{Kept()}Check the audit log in both apps, then start again."),
        };
        if (answer != UnsafeAnswer.OtherShip)
        {
            attempt[ConnectPart.SignIn] = new(ConnectState.Problem);
        }

        if (answer == UnsafeAnswer.OtherIssuer)
        {
            attempt.RemovableTab = attempt.AddedTab;
        }

        // Over first: what comes after may fail, and then nobody may go on with it, but AuditAsync goes on trying.
        await EndAsync(attempt, text);
        await AuditAsync(attempt, action, audit);

        string? Kept() => attempt.WasDocked ? "The SHIP tab you had before stays. " : null;
        string? KeptDocked() => !docked ? null
            : attempt.AddedTab is not null ? $"The tab “{attempt.TabName}” was added before that. HomePort kept it, as an ordinary docked app: remove it if that isn't your SHIP. "
            : $"The tab “{attempt.TabName}”, which you had already, stays docked: look at it under Tabs if that isn't your SHIP. ";
    }

    /// <summary>What there is to undo by hand at this attempt's SHIP, whether it set that up or found it. What can't be read isn't named.</summary>
    public async Task<ConnectUndo> UndoAsync(ShipConnectAttempt attempt)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, CancellationToken.None);
        var (preset, provider) = (OidcPresets.Find(attempt.ProviderId)!, config.GetProvider(attempt.ProviderId));
        ShipDirectorySettings? following = null;
        string? tab = null;
        await ReadsAsync(async () => following = await ShipMode.StoredAsync(store, CancellationToken.None));
        await ReadsAsync(async () => tab = (await DockedAsync(services.GetRequiredService<HomePortDb>(), store, attempt.Ship, CancellationToken.None))?.Tab.Name);
        return new(
            following is { On: true } && following.Issuer == attempt.Ship,
            provider.Enabled && OriginOf(preset, config) == attempt.Ship ? preset.NameFor(provider) : null,
            tab);
    }

    /// <summary>Whether the page offers <see cref="RemoveTabAsync"/>: only while the tab is exactly as this attempt saved it.</summary>
    public async Task<bool> CanRemoveTabAsync(ShipConnectAttempt attempt)
    {
        if (attempt.RemovableTab is not { } tab)
        {
            return false;
        }

        await using var scope = scopes.CreateAsyncScope();
        return await NotRemovableAsync(scope.ServiceProvider, tab) is null;
    }

    private static async Task<AdminError?> NotRemovableAsync(IServiceProvider services, (int Id, string Version) tab)
    {
        var store = services.GetRequiredService<SettingsStore>();
        // Nobody can tell what the tab is now, or removing it would have to write there.
        return await TabsUnreadableAsync(store, CancellationToken.None) is { } unreadable
                ? new(StatusCodes.Status409Conflict, $"HomePort can't read {unreadable} right now, so the tab wasn't removed. Restore a backup from before.")
            : await DockConnect.VersionAsync(services.GetRequiredService<HomePortDb>(), store, tab.Id, CancellationToken.None) == tab.Version ? null
            : TabChanged;
    }

    /// <summary>Removes the tab this attempt added, as <b>Delete</b> under Tabs does, and no other.</summary>
    public async Task<AdminError?> RemoveTabAsync(CurrentUser caller, string attemptId)
    {
        if (attempts.Find(attemptId, caller) is not { RemovableTab: { } tab } attempt)
        {
            return TabChanged;
        }

        var error = await AdminPage.RunAsCallerAsync(scopes, caller, time, async (services, current) =>
            current.GroupId != GroupLevels.Admin ? AdminsOnly
            : await NotRemovableAsync(services, tab) is { } not ? not
            : await TabsAdmin.DeleteForPageAsync(services, current, time, tab.Id));
        if (error is null)
        {
            attempt.RemovedTab();
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<GateConfig>().ReloadAsync(CancellationToken.None);
        }

        return error;
    }

    private static readonly AdminError AdminsOnly = new(StatusCodes.Status403Forbidden, OidcAdminActions.NotAllowed);
    private static readonly AdminError TabChanged = new(StatusCodes.Status409Conflict, "This tab was changed or removed meanwhile, so nothing was removed here. Look at it under Tabs.");

    /// <summary>The exchange, as often as the contract allows (§7), and saving what came of it.</summary>
    private async Task SignInAsync(ShipConnectAttempt attempt)
    {
        var first = true;
        while (true)
        {
            TimeSpan? again = null;
            await attempts.OneAtATime.WaitAsync();
            try
            {
                if (attempt.Ended is not null)
                {
                    return;
                }

                attempt[ConnectPart.SignIn] = new(ConnectState.Working);
                if (attempt.Registration is null)
                {
                    again = await ExchangeAsync(attempt, first);
                    first = false;
                }

                if (attempt.Registration is not null)
                {
                    await SaveAsync(attempt);
                }
            }
            finally
            {
                attempts.OneAtATime.Release();
            }

            if (again is not { } wait)
            {
                return;
            }

            await Task.Delay(wait, time);
        }
    }

    /// <summary>
    /// Sends the code once. Returns how long to wait before it may be sent again, or null when it's spent: then there's a
    /// registration on the attempt, or its step says why not.
    /// </summary>
    private async Task<TimeSpan?> ExchangeAsync(ShipConnectAttempt attempt, bool first)
    {
        if (!await OidcAdminActions.IsAdminAsync(scopes, attempt.Admin, CancellationToken.None))
        {
            await EndAsync(attempt, "Your session has ended, or you're not an Admin any more. Nothing was changed.");
            return null;
        }

        if (await UnreadableAsync() is { } unreadable)
        {
            await NotExchangedAsync(attempt, unreadable);
            return null;
        }

        if (await OtherNowAsync(attempt) is { } other)
        {
            await EndAsync(attempt, OtherConnected(other) + " Nothing was changed.");
            await AuditAsync(attempt, RefusedAction, $"Not exchanged with {attempt.Ship}: HomePort is connected to {other}");
            return null;
        }

        if (AddressChanged(attempt))
        {
            await EndAddressChangedAsync(attempt);
            return null;
        }

        // Sending it may end the secret that works now, so everything that can go wrong here is found out first.
        if (!await CanSaveAsync(attempt, first))
        {
            return null;
        }

        if (attempt.Returned!.Value + CodeLifetime <= time.GetUtcNow().UtcDateTime)
        {
            await ExpiredAsync(attempt, busy: false);
            return null;
        }

        ExchangeAnswer answer;
        attempt.Sent = true;
        try
        {
            answer = await SendAsync(new(attempt.Ship, DockRules.Origin(attempt.Host), attempt.Code!, attempt.Verifier!, attempt.AsksPeople,
                attempt.RedirectUri, attempt.SignedOutUri, attempt.LogoutUri));
            attempt.Sent = answer.Result is not (ExchangeResult.NotReached or ExchangeResult.Busy);
        }
        finally
        {
            if (attempt.Sent)
            {
                attempts.Supersede(attempt);
            }
        }

        if (answer.Result is ExchangeResult.NotReached or ExchangeResult.Busy)
        {
            var wait = answer.Result == ExchangeResult.Busy ? answer.RetryAfter : UnreachableWait;
            if (wait >= attempt.Returned!.Value + CodeLifetime - time.GetUtcNow().UtcDateTime)
            {
                await ExpiredAsync(attempt, answer.Result == ExchangeResult.Busy);
                return null;
            }

            attempt[ConnectPart.SignIn] = new(ConnectState.Working, answer.Result == ExchangeResult.Busy ? "SHIP is busy. HomePort tries again in a moment." : "HomePort's server can't reach SHIP yet. It tries again in a moment.");
            return wait;
        }

        // What the docking goes by, before anything that can fail. A registration still has to be checked.
        attempt.Outcome = answer.Result switch
        {
            ExchangeResult.Refused or ExchangeResult.Unfit => ConnectOutcome.Refused,
            ExchangeResult.Lost => ConnectOutcome.Lost,
            _ => null,
        };
        // Spent, whatever the answer was.
        attempt.Forget();
        if (answer is { Result: ExchangeResult.Granted, Registration: { } registration })
        {
            attempt.Registration = registration;
            return null;
        }

        if (answer.Result is ExchangeResult.AlreadyUsed or ExchangeResult.Mismatch)
        {
            await EndUnsafeAsync(attempt, answer.Result == ExchangeResult.Mismatch ? UnsafeAnswer.Mismatch : UnsafeAnswer.AlreadyUsed, answer.Word);
            return null;
        }

        var (action, step) = answer.Result switch
        {
            ExchangeResult.Unfit => (RefusedAction, new ConnectStep(ConnectState.Problem, "The versions of SHIP and HomePort don't fit together. Update both, then connect again." + attempt.OldSecret, ConnectNext.NewAllow)),
            ExchangeResult.Refused => (RefusedAction, new(ConnectState.Problem, "SHIP's approval has expired or something changed there meanwhile. It needs Allow once more." + attempt.OldSecret, ConnectNext.NewAllow)),
            _ => (RefusedAction, new(ConnectState.Problem, "SHIP's answer got lost on the way, so it needs Allow once more." + attempt.OldSecret, ConnectNext.NewAllow)),
        };
        attempt[ConnectPart.SignIn] = step;
        await AuditAsync(attempt, action, $"{attempt.Ship}: {answer.Word ?? "no answer"}");
        return null;

        // An error of HomePort's own on the way is an answer nobody has any more.
        async Task<ExchangeAnswer> SendAsync(ExchangeRequest request)
        {
            try
            {
                return await exchange.SendAsync(request, CancellationToken.None);
            }
            catch (Exception exception)
            {
                LogFailed(logger, exception.GetType().Name);
                return new(ExchangeResult.Lost, "HomePort failed before it had read the answer");
            }
        }
    }

    private async Task ExpiredAsync(ShipConnectAttempt attempt, bool busy)
    {
        attempt.Outcome = ConnectOutcome.NoExchange;
        attempt.Forget();
        attempt[ConnectPart.SignIn] = new(ConnectState.Problem, busy ? "SHIP is too busy to finish this in time, and the approval only holds for 2 minutes. Nothing was changed. Wait a few minutes, then connect again."
            : "HomePort's server couldn't reach SHIP in time, and the approval only holds for 2 minutes. Check that the server can open SHIP's address, then connect again.",
            ConnectNext.NewAllow);
        await AuditAsync(attempt, ExpiredAction, busy
            ? $"{attempt.Ship} was too busy to take its approval in time, so HomePort didn't use it"
            : $"The approval from {attempt.Ship} ran out before HomePort could use it");
    }

    /// <summary>
    /// Whether HomePort's sign-in uses other addresses now than SHIP was asked for: an Admin changed the public address
    /// meanwhile. What SHIP approved doesn't fit then, and nobody could sign in with it.
    /// </summary>
    private bool AddressChanged(ShipConnectAttempt attempt)
    {
        var host = DockConnect.HostFor(options, attempt.Host);
        return DockRules.Origin(host) != DockRules.Origin(attempt.Host) || Paths(options, host, attempt.ProviderId) != (attempt.RedirectUri, attempt.SignedOutUri, attempt.LogoutUri);
    }

    private async Task EndAddressChangedAsync(ShipConnectAttempt attempt)
    {
        await EndAsync(attempt, "HomePort's public address changed meanwhile, so what SHIP approved doesn't fit any more. Sign-in wasn't changed. Start again so SHIP's admin can approve the new address.");
        await AuditAsync(attempt, RefusedAction, $"{attempt.Ship}: HomePort's address changed meanwhile");
    }

    private async Task<string?> OtherNowAsync(ShipConnectAttempt attempt)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await OtherNowAsync(scope.ServiceProvider, attempt, CancellationToken.None);
    }

    private static async Task<string?> OtherNowAsync(IServiceProvider services, ShipConnectAttempt attempt, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        return Other(await OidcConfig.LoadAsync(store, cancellationToken), await ShipMode.StoredAsync(store, cancellationToken),
            [.. await ShipSignIn.AddressesAsync(services.GetRequiredService<HomePortDb>(), store, cancellationToken), attempt.Ship], attempt.Ship, attempt.ProviderId);
    }

    /// <summary>
    /// Checks SHIP's discovery document and turns sign-in on. Until this worked the registration stays on the attempt, so
    /// trying again asks nothing of SHIP's admin.
    /// </summary>
    private async Task SaveAsync(ShipConnectAttempt attempt)
    {
        var registration = attempt.Registration!;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            // Until it was complete once. Then a later try only repeats the saving.
            var discovery = attempt.DiscoveryRead ? null : await services.GetRequiredService<OidcHttp>()
                .GetDiscoveryAsync(ShipSignIn.DiscoveryUrl(attempt.Ship), fresh: true, CancellationToken.None, issuer: attempt.Ship, read: ShipConnectDiscovery.Reader(services));
            if (discovery?.MissingField() is { } missing)
            {
                await UnusableDiscoveryAsync(attempt, $"{missing} is missing");
                return;
            }

            // The right SHIP, so the docking doesn't depend on how the save goes.
            (attempt.DiscoveryRead, attempt.Outcome) = (true, ConnectOutcome.Granted);
        }
        catch (OidcOtherIssuerException)
        {
            await EndUnsafeAsync(attempt, attempt.Outcome == ConnectOutcome.Granted ? UnsafeAnswer.OtherIssuer : UnsafeAnswer.Mismatch, "discovery issuer");
            return;
        }
        catch (OidcConfigurationException)
        {
            await UnusableDiscoveryAsync(attempt, "an address in them isn't https");
            return;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException or OperationCanceledException)
        {
            attempt[ConnectPart.SignIn] = new(ConnectState.Problem, "SHIP approved it, but HomePort couldn't read SHIP's sign-in details yet. Nothing was saved." + attempt.OldSecret, ConnectNext.TryAgain);
            return;
        }

        AdminError? error;
        try
        {
            error = await CommitAsync(services, attempt, registration, rehearse: false);
        }
        catch (Exception exception)
        {
            // All of it was taken back. The registration stays here, so only the save is tried again.
            LogFailed(logger, exception.GetType().Name);
            attempt[ConnectPart.SignIn] = new(ConnectState.Problem, "Something went wrong in HomePort while it was saving sign-in, so that isn't on yet. Try again: SHIP isn't asked for anything." + attempt.OldSecret, ConnectNext.TryAgain);
            return;
        }

        if (error?.Code == AddressChangedCode)
        {
            await EndAddressChangedAsync(attempt);
            return;
        }

        if (error is not null)
        {
            var next = error.Code == "stepup.changed" ? ConnectNext.Confirm : error.Status == StatusCodes.Status403Forbidden ? ConnectNext.NewAllow : ConnectNext.TryAgain;
            attempt[ConnectPart.SignIn] = new(ConnectState.Problem, error.Message + attempt.OldSecret, next);
            if (next == ConnectNext.NewAllow)
            {
                attempt.Forget();
            }

            return;
        }

        (attempt.PeopleShared, attempt.FullApp, attempt.Registration) = (registration.People, registration.FullApp, null);
        attempt[ConnectPart.SignIn] = new(ConnectState.Done, "“Sign in with SHIP” is on. The other ways to sign in stay as they are.");
    }

    /// <summary>
    /// Whether what SHIP answers could be saved: the whole save with a made-up registration, taken back at the end. Says why not
    /// on the attempt, which then asks SHIP nothing.
    /// </summary>
    private async Task<bool> CanSaveAsync(ShipConnectAttempt attempt, bool first)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (first)
        {
            try
            {
                // Only another issuer is an answer here. A SHIP that gives none may still be setting its sign-in up, and the read
                // after the exchange decides.
                await services.GetRequiredService<OidcHttp>()
                    .GetDiscoveryAsync(ShipSignIn.DiscoveryUrl(attempt.Ship), fresh: true, CancellationToken.None, issuer: attempt.Ship, read: ShipConnectDiscovery.Reader(services));
            }
            catch (OidcOtherIssuerException)
            {
                await EndUnsafeAsync(attempt, UnsafeAnswer.Mismatch, "discovery issuer");
                return false;
            }
            catch (Exception exception) when (exception is OidcConfigurationException or HttpRequestException or JsonException or NotSupportedException or OperationCanceledException)
            {
            }
        }

        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), CancellationToken.None);
        var same = OriginOf(OidcPresets.Find(attempt.ProviderId)!, config) == attempt.Ship;
        attempt.HadSignIn |= same && config.IsUsable(attempt.ProviderId);
        var made = new ShipRegistration(same && config.GetProvider(attempt.ProviderId).ClientId is { Length: > 0 } known ? known : "homeport", ShipConnectAttempts.NewVerifier(),
            ["openid", "profile", "email", "groups"], attempt.AsksPeople, false);
        var error = await CommitAsync(services, attempt, made, rehearse: true);
        if (error is null)
        {
            return true;
        }

        if (error.Code == AddressChangedCode)
        {
            await EndAddressChangedAsync(attempt);
            return false;
        }

        await NotExchangedAsync(attempt, error.Message);
        return false;
    }

    private async Task NotExchangedAsync(ShipConnectAttempt attempt, string why)
    {
        attempt.Outcome = ConnectOutcome.NoExchange;
        attempt.Forget();
        attempt[ConnectPart.SignIn] = new(ConnectState.Problem, why + " SHIP wasn't asked for anything, so signing in is as it was.", ConnectNext.NewAllow);
        await AuditAsync(attempt, RefusedAction, $"Not exchanged with {attempt.Ship}: HomePort couldn't have saved it");
    }

    /// <summary>Saves the registration and turns sign-in on, in one transaction. A rehearsal does all of it and keeps none.</summary>
    private async Task<AdminError?> CommitAsync(IServiceProvider services, ShipConnectAttempt attempt, ShipRegistration registration, bool rehearse)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var before = (await OidcConfig.LoadAsync(store, CancellationToken.None)).GetProvider(attempt.ProviderId);
        // Here for the words, and again inside the write for the truth.
        if (await UnreadableAsync(services, CancellationToken.None) is { } unreadable)
        {
            return new AdminError(StatusCodes.Status409Conflict, unreadable);
        }

        var files = await SignInMethods.PrepareSaveAsync(services, CancellationToken.None, (attempt.ProviderId, Submitted(before, attempt, registration)));
        var error = await AdminWrite.RunAsync(db, async () => await SignInMethods.KeepAnAdminWayInAsync(services, files, async () =>
        {
            if (await OidcAdminActions.CurrentGroupAsync(db, attempt.Admin, time.GetUtcNow().UtcDateTime, CancellationToken.None) != GroupLevels.Admin)
            {
                return new AdminError(StatusCodes.Status403Forbidden, OidcAdminActions.NotAllowed);
            }

            if (AddressChanged(attempt))
            {
                return new AdminError(StatusCodes.Status409Conflict, "HomePort's public address changed.", Code: AddressChangedCode);
            }

            if (await UnreadableAsync(services, CancellationToken.None) is { } damaged)
            {
                return new AdminError(StatusCodes.Status409Conflict, damaged);
            }

            if (await OtherNowAsync(services, attempt, CancellationToken.None) is { } other)
            {
                return new AdminError(StatusCodes.Status409Conflict, OtherConnected(other));
            }

            var config = await OidcConfig.LoadAsync(store, CancellationToken.None);
            var stored = config.GetProvider(attempt.ProviderId);
            // Nobody becomes an Admin by connecting (C29 §6). Mappings from before that could do it are held back until an
            // Admin has seen who gets the level (HeldMappings), also while HomePort follows SHIP: they'd count once that stops.
            IReadOnlyList<string> hold = [];
            // The question takes SHIP's word that it only sends groups it was asked for, so without that scope they're held anyway.
            var asks = await QuestionAsync([], whileFollowing: true) is not null;
            if (asks || !registration.Scopes.Contains("groups"))
            {
                hold = [.. OidcAdminRights.AdminMappings(After(config, []), attempt.ProviderId, await db.Groups.AsNoTracking().ToListAsync(CancellationToken.None)).Select(m => m.Group)];
                if (await QuestionAsync(hold, whileFollowing: false) is not null)
                {
                    return new AdminError(StatusCodes.Status409Conflict,
                        "With HomePort's single sign-on settings as they are, this would make people Admins or Co-Admins without a group mapping. Change the group new accounts start in, or the other providers that come back on, under Single sign-on, then try again.");
                }
            }

            var call = AdminCall.ForPage(services, attempt.Admin);
            var confirmed = Confirmation.Checked(new Dictionary<ConfirmGroup, (string?, AdminError?)> { [ConfirmGroup.SignIn] = (attempt.Stamp, null) });
            if (await OidcAdminActions.SaveProviderAsync(call, attempt.ProviderId, Submitted(stored, attempt, registration), registration.Secret, confirmed, CancellationToken.None, hold: hold, turnOn: true, connected: true) is { } refused)
            {
                return refused;
            }

            // Sign-in that was broken works again, with what an Admin set up for exactly this SHIP and client: a repair brings the secret
            // back and decides nothing, so what counted before counts again, and is named.
            IReadOnlyList<HeldMapping> again = hold.Count > 0 || attempt.SignInWorked ? [] : await HeldMappings.CountingAsync(db, store, attempt.ProviderId, CancellationToken.None);
            if (again.Count > 0)
            {
                Audit(db, attempt.Admin, OidcAdminActions.AdminGroupsAction,
                    $"{attempt.ProviderId}: sign-in with {attempt.Ship} works again, so these group mappings count again: {string.Join(", ", again.Select(m => $"{DockRules.Text(m.Group, 300)} (level {m.Role})"))}");
            }

            Audit(db, attempt.Admin, DoneAction, $"Connected {attempt.Ship} as client {registration.ClientId}: sign-in on{(registration.People ? ", people shared" : null)}");
            await db.SaveChangesAsync(CancellationToken.None);
            attempt.CountAgain = rehearse ? null : again;
            return null;

            Task<RightsQuestion?> QuestionAsync(IReadOnlyList<string> held, bool whileFollowing) =>
                OidcAdminRights.QuestionAsync(db, store, now => After(now, held), CancellationToken.None, whileFollowing);

            OidcConfig After(OidcConfig now, IReadOnlyList<string> held)
            {
                var global = FormSnapshot.Copy(now.Global);
                global.Enabled = true;
                var was = now.GetProvider(attempt.ProviderId);
                var next = OidcAdminRights.AsSaved(OidcPresets.Find(attempt.ProviderId)!, was, Submitted(was, attempt, registration), now.Global);
                // Connecting lets none go, also from an address before this one.
                next.HeldGroups = [.. was.HeldGroups, .. held];
                return (now with { Global = global }).With(attempt.ProviderId, next);
            }
        }, CancellationToken.None) ?? (rehearse ? Rehearsed : null), CancellationToken.None);
        return error == Rehearsed ? null : error;
    }

    // An error takes the transaction back.
    private static readonly AdminError Rehearsed = new(StatusCodes.Status409Conflict, "Only a rehearsal.", Code: "connect.rehearsed");

    // It's from the right SHIP, but nobody could sign in with it. That's only about sign-in, and the registration is still good: trying
    // again reads just this.
    private async Task UnusableDiscoveryAsync(ShipConnectAttempt attempt, string why)
    {
        attempt.Outcome = ConnectOutcome.Granted;
        attempt[ConnectPart.SignIn] = new(ConnectState.Problem, $"SHIP's sign-in details aren't complete ({why}), so sign-in isn't on yet. Once that's put right in SHIP, try again: its admin isn't asked for anything." + attempt.OldSecret, ConnectNext.TryAgain);
        await AuditAsync(attempt, MismatchAction, $"{attempt.Ship}: discovery");
    }

    /// <summary>
    /// The provider's settings with the new registration. For a SHIP that's new here, what an Admin trusted an earlier one
    /// with goes off (linking Admins, or by a user name alone); for the same SHIP, everything else stays as it is.
    /// </summary>
    private static OidcProviderSettings Submitted(OidcProviderSettings stored, ShipConnectAttempt attempt, ShipRegistration registration)
    {
        var preset = OidcPresets.Find(attempt.ProviderId)!;
        var provider = FormSnapshot.Copy(stored);
        if (stored.ClientId.Trim().Length == 0 || preset.DiscoveryUrlFor(stored) is not { } discovery || ShipSignIn.Origin(discovery) != attempt.Ship)
        {
            provider.TrustUsernames = false;
            provider.LinkAdmins = false;
            // SHIP's signing out of both is on unless an Admin says otherwise, and nobody did for this one.
            provider.SignOutChosen = false;
            provider.BackChannelChosen = false;
            provider.PinnedKeys = [];
            provider.TwoFactor = provider.TwoFactor == OidcProviderSettings.TwoFactorEveryone ? provider.TwoFactor : OidcProviderSettings.TwoFactorAdmins;
            provider.TwoFactorAcr = ShipMode.SecondStepAcr;
        }

        provider.Enabled = true;
        provider.ClientId = registration.ClientId;
        provider.DiscoveryUrl = ShipSignIn.DiscoveryUrl(attempt.Ship);
        provider.ClientAuth = OidcProviderSettings.AuthSecret;
        provider.ClientSecretFile = string.Empty;
        provider.ClientSecretExpires = string.Empty;
        provider.Scopes = [.. registration.Scopes];
        return provider;
    }

    /// <summary>Dock's own check and saving the tab, exactly as without Connect.</summary>
    private async Task DockAsync(ShipConnectAttempt attempt)
    {
        attempt[ConnectPart.Docking] = new(ConnectState.Working);
        if (await UnreadableAsync() is { } unreadable)
        {
            attempt[ConnectPart.Docking] = new(ConnectState.Problem, unreadable, ConnectNext.TryAgain);
            return;
        }

        var values = attempt.Return!;
        await using var scope = scopes.CreateAsyncScope();
        var outcome = await DockConnect.FinishAsync(scope.ServiceProvider, attempt.Admin, attempt.State, values.Result, values.Capabilities, values.Surfaces, CancellationToken.None, values.Gated, connect: true);
        // Another Admin connected the same SHIP meanwhile: there's a tab for it, which is what this one was for too.
        if (!outcome.Succeeded && !attempt.WasDocked &&
            await DockedAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider.GetRequiredService<SettingsStore>(), attempt.Ship, CancellationToken.None) is { } other)
        {
            pairing.GiveUp(attempt.State, attempt.Admin, keep: false);
            attempt.TabName = other.Tab.Name;
            attempt[ConnectPart.Docking] = new(ConnectState.Done, $"SHIP is docked already, as the tab “{other.Tab.Name}”. Another Admin did that meanwhile, so what it may do in HomePort is what they chose.");
            return;
        }

        attempt.AddedTab = outcome is { TabId: { } tab, Added: { } version } ? (tab, version) : null;
        attempt[ConnectPart.Docking] = outcome.Succeeded ? new(ConnectState.Done, outcome.Message)
            : new(ConnectState.Problem, outcome.Message, outcome.CanRetry ? ConnectNext.TryAgain : ConnectNext.NewAllow);
    }

    /// <summary>Reads the people once, to say how many there are. Following them is the admin's click on the page for it.</summary>
    private async Task PeopleAsync(ShipConnectAttempt attempt)
    {
        if (attempt[ConnectPart.SignIn].State != ConnectState.Done)
        {
            attempt[ConnectPart.People] = new(ConnectState.LeftOut, "People come with sign-in, so that has to work first.");
            return;
        }

        if (!attempt.PeopleShared)
        {
            attempt[ConnectPart.People] = new(ConnectState.LeftOut, "SHIP's admin didn't share people with HomePort.", ConnectNext.NewAllow);
            return;
        }

        attempt[ConnectPart.People] = new(ConnectState.Working);
        if (await UnreadableAsync() is { } unreadable)
        {
            attempt[ConnectPart.People] = new(ConnectState.Problem, unreadable, ConnectNext.TryAgain);
            return;
        }

        var (snapshot, _, problem, _) = await ShipDirectoryAdmin.ReadShipAsync(scopes, attempt.Admin, CancellationToken.None, attempt.Ship);
        attempt[ConnectPart.People] = snapshot is null
            ? new(ConnectState.Problem, problem ?? "HomePort couldn't read SHIP's people.", ConnectNext.TryAgain)
            : new(ConnectState.Done, $"SHIP shares {Count(snapshot.People.Values.Count(p => !p.Removed), "person", "people")} and {Count(snapshot.Groups.Values.Count(g => !g.Hidden), "group", "groups")}. Nobody's access changed.");
    }

    private static string Count(int number, string one, string many) => $"{number.ToString("N0", CultureInfo.InvariantCulture)} {(number == 1 ? one : many)}";

    /// <summary>
    /// Writes the entry. Once the attempt has ended nobody can try again, so then an entry that can't be written is tried again by
    /// itself: it may be what raises the security alert.
    /// </summary>
    private async Task AuditAsync(ShipConnectAttempt attempt, string action, string detail)
    {
        var (admin, at) = (attempt.Admin, time.GetUtcNow().UtcDateTime);
        try
        {
            await WriteAsync();
        }
        catch (Exception exception) when (attempt.Ended is not null)
        {
            LogNotWritten(logger, action, exception.GetType().Name);
            attempts.Later.Add(WriteAsync, () => LogGivenUp(logger, action));
        }

        // Only who, when and these words: nothing of the attempt is kept for it.
        async Task WriteAsync()
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            AdminAudit.Add(db, admin, at, action, detail);
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private void Audit(HomePortDb db, CurrentUser caller, string action, string detail) => AdminAudit.Add(db, caller, time, action, detail);

    [GeneratedRegex(@"\A/(?!/)(?:[A-Za-z0-9\-._~]|/(?!/)){0,199}\z")]
    private static partial Regex ConnectPath();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z")]
    private static partial Regex Code();

    [GeneratedRegex("%(?:[01][0-9A-F]|7F)", RegexOptions.IgnoreCase)]
    private static partial Regex EncodedControl();

    [LoggerMessage(EventId = 1460, Level = LogLevel.Error, Message = "Connecting SHIP stopped with an error in HomePort ({Error})")]
    private static partial void LogFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 1462, Level = LogLevel.Warning, Message = "HomePort couldn't write '{Action}' to the audit log ({Error}), and tries again")]
    private static partial void LogNotWritten(ILogger logger, string action, string error);

    [LoggerMessage(EventId = 1463, Level = LogLevel.Error, Message = "HomePort gave up writing '{Action}' to the audit log, so no alert comes for it. Look at SHIP's audit log too")]
    private static partial void LogGivenUp(ILogger logger, string action);
}
