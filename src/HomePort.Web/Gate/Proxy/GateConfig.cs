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

    /// <summary>Experimental HomePort bar on the app's pages (<see cref="BarInjection"/>).</summary>
    public bool InjectBar { get; init; }

    /// <summary>How the bar looks while <see cref="InjectBar"/> is on.</summary>
    public GateBarStyle BarStyle { get; init; }

    /// <summary>The top bar lies over the page instead of pushing it down.</summary>
    public bool BarOverlapsPage { get; init; }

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

    /// <summary>The app's path rules, longest prefix first (<see cref="GatePathRules"/>).</summary>
    public IReadOnlyList<GateRouteRule> PathRules { get; init; } = [];
}

/// <summary>
/// The gate's routes, built from the <see cref="GatedApp"/> table and the <c>gate</c> settings. It feeds YARP's in-memory
/// config provider (one route and one cluster per app) and keeps the same apps by host for <see cref="GateMiddleware"/>.
/// Admin changes call <see cref="ReloadAsync"/>; nothing is read from appsettings.
/// </summary>
internal sealed partial class GateConfig(IServiceScopeFactory scopes, InMemoryConfigProvider proxy, HomePortOptions options, ILogger<GateConfig> logger) : IDisposable
{
    public const string RoutePrefix = "homeport-gate-";
    public const string AppIdMetadata = "homeport.gateAppId";

    // Ahead of every HomePort endpoint, should routing ever pick one of these for a gated host.
    private const int RouteOrder = -100_000;

    private readonly SemaphoreSlim _reloading = new(1, 1);
    private long _revision;
    private Snapshot _current = Snapshot.Off;
    private EndpointDataSource? _endpoints;
    private EndpointIndex? _index;

    /// <summary>True when <c>gate.proxyEnabled</c> is on and HomePort has a public URL.</summary>
    public bool Enabled => Volatile.Read(ref _current).Enabled;

    /// <summary>The enabled apps, or none while the gate is off.</summary>
    public IReadOnlyCollection<GateRoute> Routes => Volatile.Read(ref _current).ByHost.Values;

    /// <summary>HomePort's own host from <see cref="HomePortOptions.PublicUrl"/>, lower case; never proxied.</summary>
    public string? PortalHost { get; } = PublicHost(options.PublicUrl);

    /// <summary>
    /// HomePort's origin from <see cref="HomePortOptions.PublicUrl"/> (never from a request): what the framing rewrite
    /// allows. Should it ever be unusable, only framing stops (apps keep their own headers); routing never depends on it.
    /// </summary>
    public string? PortalOrigin { get; } = PublicOrigin(options.PublicUrl);

    /// <summary>
    /// <c>HomePort__FrameAncestors</c>: whoever may frame HomePort must also be allowed to frame the apps inside it
    /// (<c>frame-ancestors</c> checks every ancestor), so the framing rewrite adds them to every app's extra origins.
    /// </summary>
    public IReadOnlyList<string> HomePortFrameAncestors { get; } = [.. options.FrameAncestors.Select(GateFramingRewrite.NormalizeOrigin).OfType<string>()];

    /// <summary>The app for a request's host (after trusted proxy headers), or null when it isn't gated.</summary>
    public GateRoute? Match(HostString host)
    {
        var snapshot = Volatile.Read(ref _current);
        if (!snapshot.Enabled || string.IsNullOrEmpty(host.Host))
        {
            return null;
        }

        var name = GateSettings.NormalizeHostName(host.Host);
        return name != PortalHost && snapshot.ByHost.TryGetValue(name, out var route) ? route : null;
    }

    public GateRoute? Find(int id) => Routes.FirstOrDefault(route => route.Id == id);

    /// <summary>Reads the apps and settings again and hands YARP the new routes and clusters.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _reloading.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var gate = await ReadAsync<GateSettings>(scope.ServiceProvider, GateSettings.Section, cancellationToken);
            if (gate.LanNetworks is null || gate.LanNetworks.Any(network => network is null))
            {
                // JSON's null fits the class but not the network parser: off, like a section that can't be read at all.
                LogUnreadable(logger, GateSettings.Section);
                gate = new GateSettings();
            }
            var enabled = gate.ProxyEnabled && PortalHost is not null;
            var apps = enabled
                ? await db.GatedApps.AsNoTracking().Where(a => a.Enabled).OrderBy(a => a.Id).ToListAsync(cancellationToken)
                : [];

            var globalLan = GateRules.ParseNetworks(gate.LanNetworks).Networks;
            var (jellyfinHost, jellyfinEnabled) = enabled ? await JellyfinHostAsync(scope.ServiceProvider, cancellationToken) : (null, false);
            var revision = ++_revision;
            var byHost = new Dictionary<string, GateRoute>(StringComparer.Ordinal);
            foreach (var app in apps)
            {
                if (ToRoute(app, globalLan, PortalOrigin, HomePortFrameAncestors, revision) is { } route && route.Host != PortalHost)
                {
                    byHost.TryAdd(route.Host, route.Host == jellyfinHost ? route with { JellyfinHost = true, JellyfinSsoEnabled = jellyfinEnabled } : route);
                }
                else
                {
                    LogSkipped(logger, app.Id);
                }
            }

            var routes = byHost.Values.OrderBy(route => route.Id).ToList();
            proxy.Update([.. routes.Select(ToRouteConfig)], [.. routes.Select(ToClusterConfig)]);
            Volatile.Write(ref _current, new Snapshot(enabled, byHost.ToFrozenDictionary(StringComparer.Ordinal)));
            LogReloaded(logger, enabled ? "on" : "off", routes.Count);
        }
        finally
        {
            _reloading.Release();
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

    private async Task<(string? Host, bool Enabled)> JellyfinHostAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            return await Sso.Jellyfin.JellyfinHandoff.HostAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            LogUnreadable(logger, Sso.Jellyfin.JellyfinSsoSettings.Section);
            return (null, false);
        }
    }

    public void Dispose() => _reloading.Dispose();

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

    internal static GateRoute? ToRoute(GatedApp app, IReadOnlyList<IPNetwork> globalLan, string? portalOrigin, IReadOnlyList<string> homePortAncestors, long revision)
    {
        if (!Uri.TryCreate(app.BackendUrl, UriKind.Absolute, out var backend))
        {
            return null;
        }

        var lan = GateRules.ParseNetworks(app.LanCidrs).Networks;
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
            app.HostOnlyCookie,
            app.Maintenance,
            app.MaintenanceMessage,
            app.Framing,
            portalOrigin,
            extraOrigins,
            app.FixHttpRedirects,
            revision)
        {
            InjectBar = app.InjectBar,
            BarStyle = Enum.IsDefined(app.BarStyle) ? app.BarStyle : GateBarStyle.Pill,
            BarOverlapsPage = app.BarOverlapsPage,
            ForwardCookies = Enum.IsDefined(app.ForwardCookies) ? app.ForwardCookies : GateCookieForwarding.OnlyNamed,
            CookieAllowList = [.. app.CookieAllowList],
            ValidatorTag = GateValidators.Tag(app.Framing, portalOrigin, extraOrigins),
            PathRules = GatePathRules.Compile(app.PathRules),
        };
    }

    private static RouteConfig ToRouteConfig(GateRoute route) => new()
    {
        RouteId = route.RouteId,
        ClusterId = route.RouteId,
        Order = RouteOrder,
        // No limit: apps behind the gate take uploads of any size, streamed through (Kestrel's default stops at 30 MB).
        MaxRequestBodySize = -1,
        Match = new RouteMatch { Hosts = [route.Host], Path = "/{**catch-all}" },
        Metadata = new Dictionary<string, string> { [AppIdMetadata] = route.Id.ToString(CultureInfo.InvariantCulture) },
        Transforms =
        [
            new Dictionary<string, string> { ["RequestHeaderOriginalHost"] = route.PreserveHost ? "true" : "false" },
            new Dictionary<string, string> { ["X-Forwarded"] = "Set" },
        ],
    };

    private static ClusterConfig ToClusterConfig(GateRoute route) => new()
    {
        ClusterId = route.RouteId,
        Destinations = new Dictionary<string, DestinationConfig> { ["backend"] = new() { Address = route.Backend.AbsoluteUri } },
        HttpClient = new HttpClientConfig { DangerousAcceptAnyServerCertificate = route.AcceptAnyCertificate },
        // Long enough for long polling; a backend that sends nothing for this long is treated as down.
        HttpRequest = new ForwarderRequestConfig { ActivityTimeout = TimeSpan.FromSeconds(100) },
    };

    private static string? PublicOrigin(string? publicUrl) =>
        Uri.TryCreate(publicUrl, UriKind.Absolute, out var url) ? GateFramingRewrite.Origin(url) : null;


    private static string? PublicHost(string? publicUrl) =>
        Uri.TryCreate(publicUrl, UriKind.Absolute, out var url) ? GateSettings.NormalizeHostName(url.IdnHost) : null;

    private sealed record Snapshot(bool Enabled, FrozenDictionary<string, GateRoute> ByHost)
    {
        public static Snapshot Off { get; } = new(false, FrozenDictionary<string, GateRoute>.Empty);
    }

    private sealed record EndpointIndex(IReadOnlyList<Endpoint> List, Dictionary<string, Endpoint> ByRoute);

    [LoggerMessage(EventId = 900, Level = LogLevel.Information, Message = "Built-in gate {State}: {Count} gated host(s)")]
    private static partial void LogReloaded(ILogger logger, string state, int count);

    [LoggerMessage(EventId = 902, Level = LogLevel.Error, Message = "The settings section {Section} can't be read; the built-in gate treats it as its defaults (off) until it's saved again")]
    private static partial void LogUnreadable(ILogger logger, string section);

    [LoggerMessage(EventId = 901, Level = LogLevel.Warning, Message = "Gated app {Id} was skipped: its backend URL or host isn't usable")]
    private static partial void LogSkipped(ILogger logger, int id);
}
