using System.Collections.Concurrent;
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
    };

    /// <summary>SHIP's origin.</summary>
    public required string Origin { get; init; }

    /// <summary>The docked tab, when the person can open it.</summary>
    public string? TabName { get; init; }

    public DockManifest? Manifest { get; init; }

    /// <summary>SHIP's card for one person (<c>admin.user</c>).</summary>
    public DockSurfaceView? UserCard { get; init; }

    /// <summary>The tab was docked with a SHIP from before it said where its pages for people are.</summary>
    public bool NeedsUpdate { get; init; }

    public ShipLink? User(Guid? id, string back) => id is { } person ? Page(DockManage.Path(Manifest?.Manage.User, person, Origin), back) : null;

    public ShipLink? Group(Guid id, string back) => Page(DockManage.Path(Manifest?.Manage.Group, id, Origin), back);

    public ShipLink? NewUser(string back) => Page(Manifest?.Manage.NewUser, back);

    public ShipLink? NewGroup(string back) => Page(Manifest?.Manage.NewGroup, back);

    /// <summary>Somebody's own profile there. The path is in SHIP's contract, so it holds without a manifest.</summary>
    public ShipLink Profile => Page(Link("account") ?? "/me", null)!;

    public ShipLink Password => Page(Link("password") ?? "/password", null)!;

    public ShipLink Home => TabName is { } tab ? new(TabLink.Href(tab), false) : new(Origin, true);

    private string? Link(string rel) => Manifest?.Links.FirstOrDefault(l => l.Rel == rel)?.Path;

    private ShipLink? Page(string? template, string? back) =>
        DockRules.Path(template, Origin) is not { } path ? null
        : TabName is { } tab ? new($"{TabLink.Href(tab)}?at={Uri.EscapeDataString(path)}{(back is null ? null : $"&back={back}")}", false)
        : new(DockRules.Standalone(Origin + path), true);

    /// <summary>
    /// SHIP as somebody in <paramref name="group"/> can reach it, or null while HomePort doesn't follow it. A docked SHIP is
    /// what was agreed when it was docked; any other one is asked where its pages are when <paramref name="ask"/> names
    /// HomePort's own address.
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
        var tabs = await db.Tabs.AsNoTracking().Where(t => t.Enabled && ids.Contains(t.Id)).ToListAsync(cancellationToken);
        foreach (var tab in TabVisibility.Visible(tabs, group).Where(t => DockApps.Applies(t, apps[t.Id])))
        {
            if (DockManifest.FromSnapshot(apps[tab.Id].Manifest, origin) is { } snapshot && await DockGate.CurrentAsync(services, apps[tab.Id], cancellationToken) is null)
            {
                return new ShipDock
                {
                    Origin = origin,
                    TabName = tab.Name,
                    Manifest = snapshot,
                    UserCard = await DockSurfaces.FindAsync(db, settings, group, "admin.user", cancellationToken, services, origin),
                    NeedsUpdate = snapshot.Manage == new DockManage(),
                };
            }
        }

        return new ShipDock
        {
            Origin = origin,
            Manifest = ask is null ? null : await services.GetRequiredService<ShipManifests>().GetAsync(new Uri(origin), ask, cancellationToken),
        };
    }
}

/// <summary>What a SHIP that isn't docked says about its pages. Kept for a while, so opening a list doesn't wait for SHIP each time.</summary>
internal sealed class ShipManifests(DockFetch fetch, TimeProvider time)
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan KeepFailure = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly ConcurrentDictionary<string, (DockManifest? Manifest, DateTimeOffset Until)> _known = new(StringComparer.Ordinal);

    public async Task<DockManifest?> GetAsync(Uri ship, Uri host, CancellationToken cancellationToken)
    {
        var origin = DockRules.Origin(ship);
        if (_known.TryGetValue(origin, out var known) && time.GetUtcNow() < known.Until)
        {
            return known.Manifest;
        }

        DockManifest? manifest = null;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(Patience);
        try
        {
            manifest = (await fetch.ManifestAsync(ship, host, patience.Token)).Value;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        _known[origin] = (manifest, time.GetUtcNow() + (manifest is null ? KeepFailure : Keep));
        return manifest;
    }
}
