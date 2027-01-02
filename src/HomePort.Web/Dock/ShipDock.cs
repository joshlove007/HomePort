using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Portal;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>A page of SHIP's: in its docked tab, or in a window of its own.</summary>
public sealed record ShipLink(string Href, bool NewWindow)
{
    /// <summary>A checked path of a docked app, in its tab.</summary>
    internal static ShipLink InTab(string tab, string path, string? back = null) =>
        new($"{TabLink.Href(tab)}?at={Uri.EscapeDataString(path)}{(back is null ? null : $"&back={back}")}", false);

    public string? Target => NewWindow ? "_blank" : null;

    public string? Rel => NewWindow ? "noopener" : null;
}

/// <summary>
/// Where to do things in SHIP while HomePort follows it: its cards in HomePort's own pages and its own pages for a person
/// or group, in the docked tab when there is one. What SHIP doesn't offer is null, so no button leads nowhere. SHIP decides
/// who may do what there.
/// </summary>
public sealed record ShipDock
{
    /// <summary>HomePort's lists a page of SHIP's can lead back to, by the <c>back</c> value in the address.</summary>
    public static readonly IReadOnlyDictionary<string, (string Path, string Label)> Lists = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["users"] = ("/admin/users", "Users"),
        ["groups"] = ("/admin/groups", "Groups"),
        ["tabs"] = ("/admin/tabs", "Tabs"),
    };

    /// <summary>SHIP's origin.</summary>
    public required string Origin { get; init; }

    /// <summary>The docked tab, when the person can open it.</summary>
    public string? TabName { get; init; }

    public DockManifest? Manifest { get; init; }

    /// <summary>Its links that wait for a card (<see cref="DockHeldLinks"/>) left out; null for one that isn't docked, which shows them all.</summary>
    public DockManage? DockedLinks { get; init; }

    private DockManage? Manage => DockedLinks ?? Manifest?.Manage;

    /// <summary>SHIP's card for one person (<c>admin.user</c>).</summary>
    public DockSurfaceView? UserCard { get; init; }

    /// <summary>SHIP's card for one group (<c>admin.group</c>).</summary>
    public DockSurfaceView? GroupCard { get; init; }

    /// <summary>The tab was docked with a SHIP from before it said where its pages for people are.</summary>
    public bool NeedsUpdate { get; init; }

    /// <summary>An Admin lets the docked SHIP say that something changed there (<c>changes</c>).</summary>
    public bool TellsChanges { get; init; }

    public ShipLink? User(Guid? id, string back) => id is { } person ? Page(DockManage.Path(Manage?.User, person, Origin), back) : null;

    public ShipLink? Group(Guid id, string back) => Page(DockManage.Path(Manage?.Group, id, Origin), back);

    public ShipLink? NewUser(string back) => Page(Manage?.NewUser, back);

    public ShipLink? NewGroup(string back) => Page(Manage?.NewGroup, back);

    /// <summary>Somebody's own profile there. The path is in SHIP's contract, so it holds without a manifest.</summary>
    public ShipLink Profile => Page(Link("account") ?? "/me", null)!;

    public ShipLink Password => Page(Link("password") ?? "/password", null)!;

    public ShipLink Home => TabName is { } tab ? new(TabLink.Href(tab), false) : new(Origin, true);

    private string? Link(string rel) => Manifest?.Links.FirstOrDefault(l => l.Rel == rel)?.Path;

    private ShipLink? Page(string? template, string? back) =>
        DockRules.Path(template, Origin) is not { } path ? null
        : TabName is { } tab ? ShipLink.InTab(tab, path, back)
        : new(DockRules.Standalone(Origin + path), true);

    /// <summary>
    /// SHIP as somebody in <paramref name="group"/> can reach it, or null while HomePort doesn't follow it. A docked SHIP is
    /// what was agreed when it was docked, and its pages are only for people who can open its tab (protocol §11.5). One that
    /// isn't docked is asked where its pages are when <paramref name="ask"/> names HomePort's own address; that's never
    /// waited for (<see cref="ShipManifests"/>).
    /// </summary>
    public static async Task<ShipDock?> FindAsync(IServiceProvider services, int group, Uri? ask, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        if (await ShipMode.AddressAsync(db, cancellationToken) is not { } issuer || !Uri.TryCreate(issuer, UriKind.Absolute, out var address))
        {
            return null;
        }

        var origin = DockRules.Origin(address);
        var settings = services.GetRequiredService<SettingsStore>();
        var apps = (await DockApps.LoadAsync(settings, cancellationToken)).Apps.Where(a => a.Value.Origin == origin).ToDictionary();
        var ids = apps.Keys.ToList();
        var docked = (await db.Tabs.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync(cancellationToken)).Where(t => DockApps.Applies(t, apps[t.Id])).ToList();
        foreach (var tab in TabVisibility.Visible(docked.Where(t => t.Enabled), group))
        {
            if (DockManifest.FromSnapshot(apps[tab.Id].Manifest, origin) is { } snapshot && await DockGate.CurrentAsync(services, apps[tab.Id], cancellationToken) is null)
            {
                return new ShipDock
                {
                    Origin = origin,
                    TabName = tab.Name,
                    Manifest = snapshot,
                    DockedLinks = DockHeldLinks.Shown(apps[tab.Id], snapshot),
                    UserCard = await DockSurfaces.FindAsync(db, settings, group, "admin.user", cancellationToken, services, origin),
                    GroupCard = await DockSurfaces.FindAsync(db, settings, group, "admin.group", cancellationToken, services, origin),
                    NeedsUpdate = snapshot.Manage == new DockManage(),
                    TellsChanges = new DockedTab(apps[tab.Id], snapshot).Grants.Contains("changes"),
                };
            }
        }

        return new ShipDock
        {
            Origin = origin,
            Manifest = ask is null || docked.Count > 0 ? null : services.GetRequiredService<ShipManifests>().Get(new Uri(origin), ask),
        };
    }
}

/// <summary>
/// What a SHIP that isn't docked says about its pages. Nobody waits for it: a page gets what HomePort knows already, and
/// when that's old SHIP is asked behind it. A SHIP that doesn't answer keeps the pages it had.
/// </summary>
internal sealed partial class ShipManifests(DockFetch fetch, TimeProvider time, ILogger<ShipManifests> logger)
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan KeepFailure = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Known> _known = new(StringComparer.Ordinal);

    private sealed record Known(DockManifest? Manifest, long? Asked, TimeSpan For, bool Asking);

    /// <summary>SHIP's pages are somewhere else than HomePort knew.</summary>
    public event Action? Updated;

    public DockManifest? Get(Uri ship, Uri host)
    {
        var origin = DockRules.Origin(ship);
        lock (_lock)
        {
            var known = _known.GetValueOrDefault(origin) ?? new Known(null, null, TimeSpan.Zero, false);
            if (!known.Asking && (known.Asked is not { } asked || time.GetElapsedTime(asked) >= known.For))
            {
                _known[origin] = known with { Asking = true };
                using (ExecutionContext.SuppressFlow())
                {
                    _ = Task.Run(() => AskAsync(origin, ship, host));
                }
            }

            return known.Manifest;
        }
    }

    /// <summary>Whether HomePort learned about SHIP's pages since <paramref name="shown"/> was found.</summary>
    public bool IsNewer(ShipDock shown)
    {
        lock (_lock)
        {
            return shown.TabName is null && _known.GetValueOrDefault(shown.Origin)?.Manifest is { } manifest && manifest.Manage != shown.Manifest?.Manage;
        }
    }

    private async Task AskAsync(string origin, Uri ship, Uri host)
    {
        DockManifest? manifest = null;
        try
        {
            manifest = (await fetch.ManifestAsync(ship, host, CancellationToken.None)).Value;
        }
        catch (Exception exception)
        {
            LogNotAsked(logger, exception);
        }

        bool moved;
        lock (_lock)
        {
            var before = _known[origin].Manifest;
            moved = manifest is not null && manifest.Manage != before?.Manage;
            _known[origin] = new Known(manifest ?? before, time.GetTimestamp(), manifest is null ? KeepFailure : Keep, false);
        }

        if (moved)
        {
            Updated?.Invoke();
        }
    }

    [LoggerMessage(EventId = 786, Level = LogLevel.Warning, Message = "SHIP directory: couldn't ask SHIP where its pages are")]
    private static partial void LogNotAsked(ILogger logger, Exception exception);
}
