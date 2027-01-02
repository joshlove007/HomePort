using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// An enabled <see cref="GatedApp"/> as the gate uses it, read once per reload. <see cref="Revision"/> is the reload it came
/// from: the YARP route and cluster carry it in their id, so a request only ever goes through the endpoint built from the
/// very policy it was checked against.
/// </summary>
internal sealed record GateRoute(
    int Id,
    string Host,
    Uri Backend,
    bool AcceptAnyCertificate,
    GateMode Mode,
    int MinGroupId,
    FrozenSet<int> AllowedUserIds,
    FrozenSet<int> AllowedGroupIds,
    IReadOnlyList<IPNetwork> LanNetworks,
    IReadOnlyList<string> PathPrefixes,
    bool PreserveHost,
    bool PassPortalCookies,
    bool HostOnlyCookie,
    bool Maintenance,
    string? MaintenanceMessage,
    GateFraming Framing,
    string? PortalOrigin,
    IReadOnlyList<string> ExtraFrameOrigins,
    bool FixHttpRedirects,
    long Revision)
{
    public string RouteId => string.Create(CultureInfo.InvariantCulture, $"{GateConfig.RoutePrefix}{Id}-r{Revision}");

    /// <summary>The HomePort bar on the app's pages (<see cref="BarInjection"/>).</summary>
    public bool InjectBar { get; init; }

    /// <summary>The app is told who's signed in (<see cref="GatedApp.SendIdentityHeaders"/>, <see cref="GateTransforms"/>).</summary>
    public bool SendIdentityHeaders { get; init; } = true;

    /// <summary>How the bar looks while <see cref="InjectBar"/> is on.</summary>
    public GateBarStyle BarStyle { get; init; }

    /// <summary>The top bar lies over the page instead of pushing it down.</summary>
    public bool BarOverlapsPage { get; init; }

    /// <summary>Path mode: the app's prefix on HomePort's own host (<c>/jellyfin</c>), or null for an app with its own host.</summary>
    public string? PathPrefix { get; init; }

    /// <summary>Path mode: the app gets paths without <see cref="PathPrefix"/>.</summary>
    public bool StripPathPrefix { get; init; }

    /// <summary>The app is turned off on Admin &gt; Gate; only ever true in <see cref="GateConfig.DisabledRoutes"/>.</summary>
    public bool Disabled { get; init; }

    /// <summary>The tab HomePort made the app for, or null.</summary>
    public int? TabId { get; init; }

    /// <summary><see cref="GatedApp.ShowOnStartPage"/>, for an app without a tab of its own (<see cref="Tabs.StartPageApps"/>).</summary>
    public bool ShowOnStartPage { get; init; }

    /// <summary>The app's own part of a request path: without <see cref="PathPrefix"/> in path mode (<c>/web/index.html</c>), else the path itself.</summary>
    public PathString AppPath(PathString path) =>
        PathPrefix is { } prefix && path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase, out var rest) ? rest : path;

    /// <summary>Where the app's pages are, as people open them: <c>https://host</c>, or <c>https://host/prefix</c> in path mode (no trailing slash).</summary>
    public string PublicBase(string scheme, HostString host) => $"{scheme}://{host.ToUriComponent()}{PathPrefix}";

    /// <summary>Which of the browser's cookies the app gets (<see cref="GateCookiePolicy"/>).</summary>
    public GateCookieForwarding ForwardCookies { get; init; }

    /// <summary>The names <see cref="GateCookieForwarding.OnlyNamed"/> passes.</summary>
    public IReadOnlyList<string> CookieAllowList { get; init; } = [];

    /// <summary>The tag of the framing settings for the app's validators, or null without a framing choice (<see cref="GateValidators"/>).</summary>
    public string? ValidatorTag { get; init; }

    /// <summary>This is the host Jellyfin single sign-on hands its session to (<see cref="Sso.Jellyfin.JellyfinHandoff"/>), whether SSO is on or not.</summary>
    public bool JellyfinHost { get; init; }

    /// <summary>Jellyfin single sign-on is on (only read for the <see cref="JellyfinHost"/>).</summary>
    public bool JellyfinSsoEnabled { get; init; }

    /// <summary>The configured browser base path for Jellyfin's web pages, with no trailing slash.</summary>
    public string JellyfinBasePath { get; init; } = string.Empty;

    /// <summary>The app's path rules, longest prefix first (<see cref="GatePathRules"/>).</summary>
    public IReadOnlyList<GateRouteRule> PathRules { get; init; } = [];

    /// <summary>The app's header rules, in order, both directions (<see cref="GateHeaderRules"/>).</summary>
    public IReadOnlyList<GateRouteHeader> Headers { get; init; } = [];

    /// <summary>How long the app may stay silent (or not take what is sent) before the gate gives up (YARP's activity timeout).</summary>
    public TimeSpan ActivityTimeout { get; init; } = TimeSpan.FromSeconds(GateRules.DefaultActivityTimeoutSeconds);

    /// <summary>How long connecting to the app may take.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(GateRules.DefaultConnectTimeoutSeconds);

    /// <summary>The largest request body in bytes, or null for no limit.</summary>
    public long? MaxRequestBodyBytes { get; init; }

    /// <summary>The backend may be on this machine (<see cref="BackendConnect"/>).</summary>
    public bool AllowLocalBackend { get; init; }
}

/// <summary>
/// The gate's routes, built from the <see cref="GatedApp"/> table and the <c>gate</c> settings. It feeds YARP's in-memory
/// config provider (one route and one cluster per app) and keeps the same apps by host for <see cref="GateMiddleware"/>.
/// Admin changes call <see cref="ReloadAsync"/>; nothing is read from appsettings.
/// </summary>
internal sealed partial class GateConfig(IServiceScopeFactory scopes, InMemoryConfigProvider proxy, HomePortOptions options, GateSignInLoops loops, GateLoad load, ILogger<GateConfig> logger) : IDisposable
{
    public const string RoutePrefix = "homeport-gate-";
    public const string AppIdMetadata = "homeport.gateAppId";
    private const string ExternalSection = GatedApp.ReloadSection;

    private readonly SemaphoreSlim _checking = new(1, 1);
    private long _version;
    private string? _externalStamp;

    internal sealed class ReloadStamp
    {
        public string? Value { get; set; }
    }

    /// <summary>Lets a running web app see a gate change committed by the separate CLI process.</summary>
    public static Task PublishAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        PublishAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);

    /// <inheritdoc cref="PublishAsync(IServiceProvider, CancellationToken)"/>
    public static Task PublishAsync(SettingsStore settings, CancellationToken cancellationToken) =>
        settings.SaveAsync(ExternalSection, new ReloadStamp { Value = Guid.NewGuid().ToString("N") }, cancellationToken);

    /// <summary>Reads the shared stamp only when another connection committed; reloads the routes if the CLI changed the gate.</summary>
    public async Task CheckExternalAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<DatabaseVersion>() is not { } versions)
        {
            return;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var version = versions.Read(db);
        if (version == Volatile.Read(ref _version))
        {
            return;
        }

        await _checking.WaitAsync(cancellationToken);
        try
        {
            if (version == _version)
            {
                return;
            }

            var stamp = await db.Settings.AsNoTracking().Where(s => s.Name == ExternalSection).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
            if (stamp != _externalStamp)
            {
                await ReloadAsync(CancellationToken.None);
            }

            _version = version;
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>Cluster metadata: the connect timeout in seconds, read by the gate's HTTP client factory.</summary>
    public const string ConnectTimeoutMetadata = "homeport.connectTimeout";

    /// <summary>On a cluster whose app allows a local backend (<see cref="BackendConnect"/>).</summary>
    public const string AllowLocalMetadata = "homeport.allowLocalBackend";

    // Ahead of every HomePort endpoint, should routing ever pick one of these for a gated host.
    private const int RouteOrder = -100_000;

    private const string NotServed = "HomePort can't use its settings, so nobody gets in. HomePort's log says why.";

    private const string NothingServed = "HomePort couldn't load the gate's settings, so nobody gets in. Save an app or the gate to try again; HomePort's log says why.";

    private readonly SemaphoreSlim _reloading = new(1, 1);
    private long _revision;
    private Snapshot _current = Snapshot.Off;
    private bool _standardPort = true;
    private string? _sharedCookieDomain;
    private EndpointDataSource? _endpoints;
    private EndpointIndex? _index;

    /// <summary>True when <c>gate.proxyEnabled</c> is on and HomePort has a public URL.</summary>
    public bool Enabled => Volatile.Read(ref _current).Enabled;

    /// <summary>The enabled apps, path-mode ones included, or none while the gate is off.</summary>
    public IReadOnlyCollection<GateRoute> Routes => Volatile.Read(ref _current) is var snapshot ? [.. snapshot.ByHost.Values, .. snapshot.ByPrefix] : [];

    /// <summary>
    /// The path-mode app a request path belongs to (<c>/jellyfin</c> and everything under it, matched by whole segments,
    /// ignoring case), on any host that isn't a gated app's; null otherwise.
    /// </summary>
    public GateRoute? MatchPath(PathString path)
    {
        var snapshot = Volatile.Read(ref _current);
        return snapshot.Enabled ? snapshot.ByPrefix.FirstOrDefault(route => path.StartsWithSegments(route.PathPrefix, StringComparison.OrdinalIgnoreCase)) : null;
    }

    /// <summary>HomePort's own host from <see cref="HomePortOptions.PublicUrl"/>, lower case; never proxied.</summary>
    public string? PortalHost => options.Address.PortalHost;

    /// <summary>
    /// HomePort's origin from <see cref="HomePortOptions.PublicUrl"/> (never from a request): what the framing rewrite
    /// allows. Should it ever be unusable, only framing stops (apps keep their own headers); routing never depends on it.
    /// </summary>
    public string? PortalOrigin => options.Address.PortalOrigin;

    /// <summary>
    /// <c>HomePort__FrameAncestors</c>: whoever may frame HomePort must also be allowed to frame the apps inside it
    /// (<c>frame-ancestors</c> checks every ancestor), so the framing rewrite adds them to every app's extra origins.
    /// </summary>
    public IReadOnlyList<string> HomePortFrameAncestors => options.Address.FrameOrigins;

    /// <summary>The app for a request's host (after trusted proxy headers), or null when it isn't gated.</summary>
    public GateRoute? Match(HostString host)
    {
        var snapshot = Volatile.Read(ref _current);
        if (!snapshot.Enabled || string.IsNullOrEmpty(host.Host))
        {
            return null;
        }

        var name = GateSettings.NormalizeHostName(host.HostName());
        return name != PortalHost && snapshot.ByHost.TryGetValue(name, out var route) ? route : null;
    }

    /// <summary>
    /// The apps health checks cover: those the gate serves, and, whether or not it's on, those forward auth decides for.
    /// </summary>
    public IReadOnlyList<GateRoute> HealthRoutes => [.. Routes.UnionBy(Volatile.Read(ref _current).ForwardAuthByHost.Values, route => route.Id)];

    /// <summary>
    /// The apps turned off on Admin &gt; Gate while the gate is on, only for the menu to say so (<see cref="Tabs.PortalMenu"/>):
    /// nothing is served, checked or decided by them.
    /// </summary>
    public IReadOnlyList<GateRoute> DisabledRoutes => Volatile.Read(ref _current).Disabled;

    /// <summary>Why nobody gets into any app although the gate is on (<see cref="GateLoad"/>), in words for the admin pages, or null.</summary>
    public string? LoadProblem => load.Failed && Enabled ? NothingServed : null;

    /// <summary>Why nobody gets into this app now although it's on, in words for its admin page, or null.</summary>
    public string? Refusal(int id) => Volatile.Read(ref _current).Refused.GetValueOrDefault(id) ?? (Find(id) is null ? null : LoadProblem);

    /// <summary>Another object after every reload, for telling whether the rules may have changed.</summary>
    internal object CurrentRules => Volatile.Read(ref _current);

    /// <summary>
    /// HomePort's address <paramref name="publicUrl"/> with the port its apps are reached on (<see cref="GateSettings.AppsAt(Uri)"/>);
    /// null when it's no address. As of the last reload.
    /// </summary>
    public Uri? AppsAt(string? publicUrl) => Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) ? AppsAt(portal) : null;

    /// <inheritdoc cref="AppsAt(string?)"/>
    public Uri AppsAt(Uri portal) => GateSettings.AppsAt(portal, Volatile.Read(ref _standardPort) ? GateAppPort.Standard : GateAppPort.HomePort);

    public GateRoute? Find(int id) => Routes.FirstOrDefault(route => route.Id == id);

    /// <summary>
    /// The enabled app with a host of its own whose rules a forward-auth check asks for (<c>host</c> or <c>host:port</c>),
    /// whether or not the gate itself is on; null for any other name, path-mode apps and HomePort's own host.
    /// </summary>
    public GateRoute? MatchForwardAuth(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 255 || !Uri.TryCreate($"http://{host}/", UriKind.Absolute, out var uri) ||
            uri.PathAndQuery != "/" || uri.UserInfo.Length > 0)
        {
            return null;
        }

        var name = GateSettings.NormalizeHostName(uri.HostName());
        return name != PortalHost && Volatile.Read(ref _current).ForwardAuthByHost.TryGetValue(name, out var route) ? route : null;
    }

    /// <summary>
    /// The domain the Organizr-compatible cookie is shared on (<c>HomePort__CookieDomain</c>), or null when it stays on
    /// HomePort's host (no cookie domain, or <c>signin.organizrCookieHostOnly</c>). As of the last reload.
    /// </summary>
    public string? SharedCookieDomain => Volatile.Read(ref _sharedCookieDomain);

    /// <summary>
    /// Whether an app on <paramref name="host"/> signs people in with the handshake (<see cref="GateHandshake"/>): when
    /// it asks to, and always when no HomePort cookie reaches its host. HomePort's own session cookie never leaves
    /// HomePort's host, so without the shared Organizr cookie the app would send the browser to sign in forever.
    /// Path-mode apps live on HomePort's host and never need it.
    /// </summary>
    public static bool UsesHandshake(string host, string? pathPrefix, bool hostOnlyCookie, string? sharedCookieDomain) =>
        pathPrefix is null && (hostOnlyCookie || !AppAddresses.CookieReaches(sharedCookieDomain, GateSettings.NormalizeHostName(host).Split(':')[0]));

    /// <inheritdoc cref="UsesHandshake(string, string?, bool, string?)"/>
    public bool UsesHandshake(GatedApp app) => UsesHandshake(app.Host, app.PathPrefix, app.HostOnlyCookie, SharedCookieDomain);

    /// <summary>Reads the apps and settings again and hands YARP the new routes and clusters.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _reloading.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var externalStamp = await db.Settings.AsNoTracking().Where(s => s.Name == ExternalSection).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
            var gate = await ReadAsync<GateSettings>(scope.ServiceProvider, GateSettings.Section, cancellationToken);
            if (gate.LanNetworks is null || gate.LanNetworks.Any(network => network is null))
            {
                // JSON's null fits the class but not the network parser: off, like a section that can't be read at all.
                LogUnreadable(logger, GateSettings.Section);
                gate = new GateSettings();
            }
            var enabled = gate.ProxyEnabled && PortalHost is not null;
            var signin = await ReadAsync<Auth.SigninSettings>(scope.ServiceProvider, Auth.SigninSettings.Section, cancellationToken);
            var sharedCookieDomain = signin.OrganizrCookieHostOnly || string.IsNullOrWhiteSpace(options.CookieDomain) ? null : options.CookieDomain.Trim();
            Volatile.Write(ref _sharedCookieDomain, sharedCookieDomain);
            // Forward auth reads the apps' rules whether or not HomePort proxies them (docs/forward-auth.md "One app's rules").
            var allApps = await db.GatedApps.AsNoTracking().OrderBy(a => a.Id).ToListAsync(cancellationToken);
            var enabledApps = allApps.Where(a => a.Enabled).ToList();
            if (gate.AppPort is null && allApps.Count == 0 && await StartWithOwnPortAsync(scope.ServiceProvider, cancellationToken))
            {
                gate.AppPort = GateAppPort.HomePort;
            }

            Volatile.Write(ref _standardPort, gate.AppPort != GateAppPort.HomePort);
            var apps = enabled ? enabledApps : [];

            var secrets = await GateHeaderRules.ReadSecretsAsync(scope.ServiceProvider.GetRequiredService<SecretStore>(), apps, cancellationToken);
            var globalLan = GateRules.ParseNetworks(gate.LanNetworks).Networks;
            var (jellyfinHost, jellyfinEnabled, jellyfinBasePath) = enabled ? await JellyfinHostAsync(scope.ServiceProvider, AppsAt(options.PublicUrl), cancellationToken) : (null, false, string.Empty);
            var revision = ++_revision;
            var byHost = new Dictionary<string, GateRoute>(StringComparer.Ordinal);
            var byPrefix = new List<GateRoute>();
            // Only path-mode apps need HomePort's own path segments. Listing them builds every endpoint, and the first reload
            // runs while endpoints are still being mapped, so doing it for every reload made routing build them again for
            // each one mapped after it.
            HashSet<string>? reserved = null;
            var refused = new Dictionary<int, string>();
            foreach (var app in apps)
            {
                if (app.PathPrefix is not null)
                {
                    // Path mode: only with the Admin's confirmation, and never over one of HomePort's own paths.
                    if (PortalHost is not null && app.SameOriginConfirmed && IsUsablePrefix(app.PathPrefix, reserved ??= AppSlugs.Reserved(scope.ServiceProvider)) &&
                        ToRoute(app, globalLan, PortalOrigin, HomePortFrameAncestors, revision, secrets) is { } pathRoute &&
                        !byPrefix.Any(other => string.Equals(other.PathPrefix, pathRoute.PathPrefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        byPrefix.Add(pathRoute with { Host = PortalHost });
                    }
                    else
                    {
                        refused[app.Id] = NotServed;
                        LogSkipped(logger, app.Id);
                    }

                    continue;
                }

                if (ToRoute(app, globalLan, PortalOrigin, HomePortFrameAncestors, revision, secrets) is { } route && route.Host != PortalHost)
                {
                    route = route with { HostOnlyCookie = UsesHandshake(route.Host, null, route.HostOnlyCookie, sharedCookieDomain) };
                    byHost.TryAdd(route.Host, route.Host == jellyfinHost ? route with { JellyfinHost = true, JellyfinSsoEnabled = jellyfinEnabled, JellyfinBasePath = jellyfinBasePath } : route);
                }
                else
                {
                    refused[app.Id] = NotServed;
                    LogSkipped(logger, app.Id);
                }
            }

            var forwardAuth = new Dictionary<string, GateRoute>(StringComparer.Ordinal);
            foreach (var app in enabledApps.Where(app => app.PathPrefix is null))
            {
                if (ToRoute(app, globalLan, PortalOrigin, HomePortFrameAncestors, revision) is { } route && route.Host != PortalHost)
                {
                    forwardAuth.TryAdd(route.Host, route);
                }
            }

            List<GateRoute> disabled = !enabled ? [] : [.. allApps.Where(app => !app.Enabled)
                .Select(app => (App: app, Route: ToRoute(app, globalLan, PortalOrigin, HomePortFrameAncestors, revision)))
                .Where(app => app.Route is not null)
                .Select(app => app.Route! with { Disabled = true, Host = app.App.PathPrefix is null ? app.Route!.Host : PortalHost! })];

            var routes = byHost.Values.Concat(byPrefix).OrderBy(route => route.Id).ToList();
            await Dock.DockGate.RecordRoutesAsync(db, scope.ServiceProvider.GetRequiredService<SettingsStore>(),
                byHost.Keys, cancellationToken);
            // YARP takes all of it or nothing, so each app is checked by itself first. One it doesn't take is left out of YARP
            // only: its name stays the gate's, its rules still count, and whoever passes them gets the "unavailable" page.
            var validator = scope.ServiceProvider.GetRequiredService<IConfigValidator>();
            var accepted = new List<(RouteConfig Route, ClusterConfig Cluster)>();
            foreach (var route in routes)
            {
                var (routeConfig, clusterConfig) = (ToRouteConfig(route), ToClusterConfig(route));
                if (await RefusalAsync(validator, routeConfig, clusterConfig) is { } reason)
                {
                    LogRefused(logger, route.Id, reason);
                    refused[route.Id] = HostNames.Readable(route.Host) is null
                        ? "Its web address isn't a valid name, so nobody gets in."
                        : NotServed;
                    continue;
                }

                accepted.Add((routeConfig, clusterConfig));
            }

            proxy.Update([.. accepted.Select(app => app.Route)], [.. accepted.Select(app => app.Cluster)]);
            // Longest prefix first, so /apps/x wins over a (never reserved, but possible) /apps.
            Volatile.Write(ref _current, new Snapshot(enabled, byHost.ToFrozenDictionary(StringComparer.Ordinal), [.. byPrefix.OrderByDescending(route => route.PathPrefix!.Length)])
            {
                ForwardAuthByHost = forwardAuth.ToFrozenDictionary(StringComparer.Ordinal),
                Disabled = disabled,
                Refused = refused.ToFrozenDictionary(),
            });
            _externalStamp = externalStamp;
            // Whatever changed (an app, the gate, where the shared cookie goes) may have fixed a loop: count afresh.
            loops.ForgetAll();
            LogReloaded(logger, enabled ? "on" : "off", routes.Count);
        }
        finally
        {
            _reloading.Release();
        }
    }

    /// <summary>
    /// Without gated apps nothing depends on their port yet, so they start on HomePort's own. Saved now, because once there's an app
    /// "nothing saved" means an install from before the setting.
    /// </summary>
    private static async Task<bool> StartWithOwnPortAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var (db, settings) = (services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>());
        var saved = false;
        try
        {
            await Admin.AdminWrite.RunUpkeepAsync(db, async () =>
            {
                var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
                if (gate.AppPort is null && !await db.GatedApps.AnyAsync(cancellationToken))
                {
                    gate.AppPort = GateAppPort.HomePort;
                    await settings.SaveAsync(GateSettings.Section, gate, cancellationToken);
                    saved = true;
                }

                return null;
            }, cancellationToken);
            return saved;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or System.Data.Common.DbException or DbUpdateException)
        {
            // Settings that can't be read, or a busy database: the next reload tries again.
            return false;
        }
    }

    private static async Task<string?> RefusalAsync(IConfigValidator validator, RouteConfig route, ClusterConfig cluster)
    {
        try
        {
            var errors = (await validator.ValidateRouteAsync(route)).Concat(await validator.ValidateClusterAsync(cluster)).ToList();
            return errors.Count == 0 ? null : string.Join(" ", errors.Select(error => error.Message));
        }
        catch (Exception e)
        {
            // Settings the check itself stumbles over would stop everything just the same.
            return e.GetType().Name;
        }
    }

    // A section that doesn't fit its class (an old or hand-edited database) reads as its defaults, so the gate stays off
    // rather than stopping HomePort; it's logged, and saving the gate page writes it again.
    private async Task<T> ReadAsync<T>(IServiceProvider services, string section, CancellationToken cancellationToken)
        where T : class, new()
    {
        try
        {
            return await services.GetRequiredService<SettingsStore>().GetAsync<T>(section, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            LogUnreadable(logger, section);
            return new T();
        }
    }

    private async Task<(string? Host, bool Enabled, string BasePath)> JellyfinHostAsync(IServiceProvider services, Uri? apps, CancellationToken cancellationToken)
    {
        try
        {
            return await Sso.Jellyfin.JellyfinHandoff.HostAsync(services.GetRequiredService<SettingsStore>(), apps, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            LogUnreadable(logger, Sso.Jellyfin.JellyfinSsoSettings.Section);
            return (null, false, string.Empty);
        }
    }

    public void Dispose()
    {
        _checking.Dispose();
        _reloading.Dispose();
    }

    /// <summary>Where YARP's route endpoints live (the data source <c>MapReverseProxy</c> added).</summary>
    internal void UseEndpoints(EndpointDataSource source) => _endpoints = source;

    /// <summary>YARP's endpoint for <paramref name="route"/>, or null if YARP hasn't applied it yet.</summary>
    public Endpoint? EndpointFor(GateRoute route)
    {
        if (_endpoints is not { } source)
        {
            return null;
        }

        // YARP keeps one list until its config changes, so the index is rebuilt only then.
        var list = source.Endpoints;
        var index = Volatile.Read(ref _index);
        if (index is null || !ReferenceEquals(index.List, list))
        {
            var byRoute = new Dictionary<string, Endpoint>(StringComparer.Ordinal);
            foreach (var endpoint in list)
            {
                if (endpoint.Metadata.GetMetadata<RouteModel>() is { } model)
                {
                    byRoute[model.Config.RouteId] = endpoint;
                }
            }

            index = new EndpointIndex(list, byRoute);
            Volatile.Write(ref _index, index);
        }

        return index.ByRoute.GetValueOrDefault(route.RouteId);
    }

    /// <param name="headerSecrets">The secret header values by key; without them (the callers that never forward) those rules have none.</param>
    internal static GateRoute? ToRoute(
        GatedApp app, IReadOnlyList<IPNetwork> globalLan, string? portalOrigin, IReadOnlyList<string> homePortAncestors, long revision,
        IReadOnlyDictionary<string, string>? headerSecrets = null)
    {
        if (!Uri.TryCreate(app.BackendUrl, UriKind.Absolute, out var backend))
        {
            return null;
        }

        var lan = GateRules.ParseNetworks(app.LanCidrs).Networks;
        // A number HomePort doesn't know is the strict choice.
        var framing = Enum.IsDefined(app.Framing) ? app.Framing : GateFraming.OnlyHomePort;
        IReadOnlyList<string> extraOrigins = [.. app.ExtraFrameAncestors.Select(GateFramingRewrite.NormalizeOrigin).OfType<string>().Concat(homePortAncestors).Distinct(StringComparer.OrdinalIgnoreCase)];
        return new GateRoute(
            app.Id,
            GateSettings.NormalizeHostName(app.Host),
            backend,
            app.AcceptAnyCertificate,
            app.Mode,
            app.MinGroupId,
            app.AllowedUserIds.ToFrozenSet(),
            app.AllowedGroupIds.ToFrozenSet(),
            lan.Count > 0 ? lan : globalLan,
            app.PathPrefixes,
            app.PreserveHost,
            app.PassPortalCookies,
            app.HostOnlyCookie && app.PathPrefix is null,
            app.Maintenance,
            app.MaintenanceMessage,
            framing,
            portalOrigin,
            extraOrigins,
            app.FixHttpRedirects,
            revision)
        {
            InjectBar = app.InjectBar,
            SendIdentityHeaders = app.SendIdentityHeaders,
            BarStyle = Enum.IsDefined(app.BarStyle) ? app.BarStyle : GateBarStyle.Pill,
            BarOverlapsPage = app.BarOverlapsPage,
            PathPrefix = app.PathPrefix,
            StripPathPrefix = app.PathPrefix is not null && app.StripPathPrefix,
            AllowLocalBackend = app.AllowLocalBackend,
            TabId = app.TabId,
            ShowOnStartPage = app.ShowOnStartPage && app.TabId is null,
            ForwardCookies = Enum.IsDefined(app.ForwardCookies) ? app.ForwardCookies : GateCookieForwarding.OnlyNamed,
            CookieAllowList = [.. app.CookieAllowList],
            ValidatorTag = GateValidators.Tag(framing, portalOrigin, extraOrigins),
            PathRules = GatePathRules.Compile(app.PathRules),
            Headers = GateHeaderRules.Compile(app.HeaderRules, headerSecrets),
            // Out of range (a row from before the setting existed reads 0): the defaults.
            ActivityTimeout = TimeSpan.FromSeconds(GateRules.IsActivityTimeout(app.ActivityTimeoutSeconds) ? app.ActivityTimeoutSeconds : GateRules.DefaultActivityTimeoutSeconds),
            ConnectTimeout = TimeSpan.FromSeconds(app.ConnectTimeoutSeconds is { } connect && GateRules.IsConnectTimeout(connect) ? connect : GateRules.DefaultConnectTimeoutSeconds),
            MaxRequestBodyBytes = app.MaxRequestBodyMegabytes is { } megabytes && GateRules.IsBodyLimit(megabytes) ? megabytes * 1024L * 1024 : null,
        };
    }

    private static RouteConfig ToRouteConfig(GateRoute route) => new()
    {
        RouteId = route.RouteId,
        ClusterId = route.RouteId,
        Order = RouteOrder,
        // No limit unless the app has one: uploads of any size stream through (Kestrel's default stops at 30 MB).
        MaxRequestBodySize = route.MaxRequestBodyBytes ?? -1,
        // YARP wants international names in their readable form.
        Match = route.Host.Contains(':', StringComparison.Ordinal)
            // A path app of a HomePort on an IPv6 address: routing can't read one as a host and would fail every request. The bracket ends it, so nothing else starts like this.
            ? new RouteMatch { Headers = [new RouteHeader { Name = "Host", Values = [$"[{route.Host}]"], Mode = HeaderMatchMode.HeaderPrefix }], Path = route.PathPrefix + "/{**catch-all}" }
            : new RouteMatch { Hosts = [HostNames.Readable(route.Host) ?? route.Host], Path = route.PathPrefix + "/{**catch-all}" },
        Metadata = new Dictionary<string, string> { [AppIdMetadata] = route.Id.ToString(CultureInfo.InvariantCulture) },
        Transforms = route.PathPrefix is { } prefix
            ?
            [
                new Dictionary<string, string> { ["RequestHeaderOriginalHost"] = route.PreserveHost ? "true" : "false" },
                new Dictionary<string, string> { ["X-Forwarded"] = "Set" },
                // Path mode: where the app lives, for apps that build links from it; stripped or not, as configured.
                new Dictionary<string, string> { ["RequestHeader"] = "X-Forwarded-Prefix", ["Set"] = prefix },
                .. route.StripPathPrefix ? [new Dictionary<string, string> { ["PathRemovePrefix"] = prefix }] : Array.Empty<Dictionary<string, string>>(),
            ]
            :
            [
                new Dictionary<string, string> { ["RequestHeaderOriginalHost"] = route.PreserveHost ? "true" : "false" },
                new Dictionary<string, string> { ["X-Forwarded"] = "Set" },
            ],
    };

    /// <summary>
    /// A path-mode prefix the gate may serve: <c>/&lt;slug&gt;</c> whose slug isn't one of HomePort's own first segments,
    /// or <c>/apps/&lt;slug&gt;</c>. Slugs are lower-case letters, digits and hyphens.
    /// </summary>
    internal static bool IsUsablePrefix(string prefix, IReadOnlySet<string> reserved)
    {
        var parts = prefix.Split('/');
        static bool IsSlug(string part) => part.Length is > 0 and <= AppSlugs.MaxLength && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
        return parts switch
        {
            ["", var slug] => IsSlug(slug) && !reserved.Contains(slug),
            ["", AppSlugs.FallbackSegment, var slug] => IsSlug(slug),
            _ => false,
        };
    }

    private static ClusterConfig ToClusterConfig(GateRoute route) => new()
    {
        ClusterId = route.RouteId,
        Destinations = new Dictionary<string, DestinationConfig> { ["backend"] = new() { Address = route.Backend.AbsoluteUri } },
        HttpClient = new HttpClientConfig { DangerousAcceptAnyServerCertificate = route.AcceptAnyCertificate },
        // The app's own idle limit (100 s unless an admin chose otherwise): a backend that sends nothing for this long is treated as down.
        HttpRequest = new ForwarderRequestConfig { ActivityTimeout = route.ActivityTimeout },
        Metadata = new Dictionary<string, string>
        {
            [ConnectTimeoutMetadata] = route.ConnectTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture),
            [AllowLocalMetadata] = route.AllowLocalBackend ? "true" : "false",
        },
    };

    private sealed record Snapshot(bool Enabled, FrozenDictionary<string, GateRoute> ByHost, IReadOnlyList<GateRoute> ByPrefix)
    {
        public static Snapshot Off { get; } = new(false, FrozenDictionary<string, GateRoute>.Empty, []);

        /// <summary>Every enabled app with a host of its own, gate on or off, for <see cref="MatchForwardAuth"/>.</summary>
        public FrozenDictionary<string, GateRoute> ForwardAuthByHost { get; init; } = FrozenDictionary<string, GateRoute>.Empty;

        /// <summary>The apps that are turned off, for <see cref="DisabledRoutes"/>.</summary>
        public IReadOnlyList<GateRoute> Disabled { get; init; } = [];

        /// <summary>The apps that are on but closed because their settings can't be used, for <see cref="Refusal"/>.</summary>
        public FrozenDictionary<int, string> Refused { get; init; } = FrozenDictionary<int, string>.Empty;
    }

    private sealed record EndpointIndex(IReadOnlyList<Endpoint> List, Dictionary<string, Endpoint> ByRoute);

    [LoggerMessage(EventId = 900, Level = LogLevel.Information, Message = "Built-in gate {State}: {Count} gated host(s)")]
    private static partial void LogReloaded(ILogger logger, string state, int count);

    [LoggerMessage(EventId = 902, Level = LogLevel.Error, Message = "The settings section {Section} can't be read; the built-in gate treats it as its defaults (off) until it's saved again")]
    private static partial void LogUnreadable(ILogger logger, string section);

    [LoggerMessage(EventId = 903, Level = LogLevel.Error, Message = "Gated app {Id} is closed: its settings can't be used. {Reason}")]
    private static partial void LogRefused(ILogger logger, int id, string reason);

    [LoggerMessage(EventId = 901, Level = LogLevel.Warning, Message = "Gated app {Id} was skipped: its backend URL or host isn't usable")]
    private static partial void LogSkipped(ILogger logger, int id);
}
