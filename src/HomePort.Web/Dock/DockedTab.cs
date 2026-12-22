using System.Text.Json;
using HomePort.Web.Tabs;

namespace HomePort.Web.Dock;

/// <summary>
/// A docked tab as the portal shows it: its Dock entry and manifest snapshot, and what that means for its pane (the
/// iframe attributes of protocol §13.4 and the data <c>dock-host.js</c> reads).
/// </summary>
internal sealed record DockedTab(DockApp App, DockManifest Manifest)
{
    /// <summary>
    /// The tab's Dock side, or null when it has none or it no longer applies: only an iframe tab whose stored address
    /// has no URL variables and still opens the entry's origin.
    /// </summary>
    public static DockedTab? For(MenuTab tab, DockApps apps)
    {
        if (tab.Kind != TabKind.Iframe || apps.Apps.GetValueOrDefault(tab.Tab.Id) is not { } app ||
            tab.Tab.Url is not { } url || url.Contains('{', StringComparison.Ordinal) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var address) || DockRules.Origin(address) != app.Origin)
        {
            return null;
        }

        return DockManifest.FromSnapshot(app.Manifest, app.Origin) is { } manifest ? new DockedTab(app, manifest) : null;
    }

    public IReadOnlyList<string> Grants => DockRules.Tokens(App.Grants);

    /// <summary>
    /// The pane's <c>sandbox</c> (the base set plus the approved extras, never top navigation), <c>allow</c> (the
    /// granted features, then <c>'none'</c> for every restricted one) and <c>referrerpolicy</c> (none).
    /// </summary>
    public FramePolicy Frame => new(
        DockRules.Join([.. DockRules.Tokens(DockGrants.BaseSandbox), .. DockGrants.Known(DockRules.Tokens(App.Sandbox), DockGrants.Sandbox)]),
        string.Join("; ", DockGrants.Known(DockRules.Tokens(App.Permissions), DockGrants.Permissions)),
        "no-referrer");

    /// <summary>The search limits dock-host.js enforces: at most 20 results and 1,500 ms whatever the manifest says.</summary>
    public string SearchJson => JsonSerializer.Serialize(new
    {
        max = Math.Min(Manifest.Search.MaxResults, 20),
        timeout = Math.Min(Manifest.Search.TimeoutMs, 1500),
        min = Manifest.Search.MinQueryLength,
    });

    /// <summary>The sections shown before the app sends its live list: only those without <c>requires</c> (protocol §11.2).</summary>
    public string SectionsJson => JsonSerializer.Serialize(Manifest.Sections.Where(s => s.Requires is null).Select(s => new { id = s.Id, label = s.Label, path = s.Path }));

    /// <summary>Where the pane starts: the app's page for a deep link <c>?at=</c> that passes §9, else the tab's address.</summary>
    public string Start(string url, string? at) => DockRules.Path(at, App.Origin) is { } path ? App.Origin + path : url;
}
