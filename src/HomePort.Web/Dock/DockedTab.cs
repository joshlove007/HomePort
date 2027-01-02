using System.Text.Json;
using HomePort.Web.Tabs;

namespace HomePort.Web.Dock;

/// <summary>
/// A docked tab as the portal shows it: its Dock entry and manifest snapshot, and what that means for its pane (the
/// iframe attributes of protocol §13.4 and the data <c>dock-host.js</c> reads).
/// </summary>
internal sealed record DockedTab(DockApp App, DockManifest Manifest)
{
    public string? Pause { get; init; }

    /// <summary>
    /// The tab's Dock side, or null when it has none or it no longer applies: only an iframe tab whose stored address
    /// has no URL variables and still opens the entry's origin.
    /// </summary>
    public static DockedTab? For(MenuTab tab, DockApps apps)
    {
        if (tab.Kind != TabKind.Iframe || apps.Apps.GetValueOrDefault(tab.Tab.Id) is not { } app || !DockApps.Applies(tab.Tab, app))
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
    public FramePolicy Frame => FrameWith(App);

    /// <summary>The same with nothing approved.</summary>
    public static FramePolicy Nothing { get; } = FrameWith(new DockApp());

    private static FramePolicy FrameWith(DockApp app) => new(
        DockRules.Join([.. DockRules.Tokens(DockGrants.BaseSandbox), .. DockGrants.Known(DockRules.Tokens(app.Sandbox), DockGrants.Sandbox)]),
        string.Join("; ", DockGrants.Known(DockRules.Tokens(app.Permissions), DockGrants.Permissions)),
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

    /// <summary>
    /// HomePort's copies of the section icons by section id, or null when there are none. Every section's, since the live
    /// list may show ones with <c>requires</c>; dock-ui.js never takes an icon from the app's messages (H19).
    /// </summary>
    public string? SectionIconsJson
    {
        get
        {
            var icons = Manifest.Sections.Where(s => s.Icon is not null).Select(s => s.Id).Distinct()
                .Where(id => App.SectionIcons.TryGetValue(id, out var file) && TabIcons.IsUploadFileName(file))
                .ToDictionary(id => id, id => TabIcons.UploadPath + App.SectionIcons[id]);
            return icons.Count == 0 ? null : JsonSerializer.Serialize(icons);
        }
    }

    /// <summary>The same-site, https badge read, only for a pairing granted badge (protocol §8.5).</summary>
    public string? BadgesUrl(Uri host) =>
        Grants.Contains("badge") && Manifest.BadgesPath is { } path && host.Scheme == Uri.UriSchemeHttps &&
        Uri.TryCreate(App.Origin, UriKind.Absolute, out var app) && app.Scheme == Uri.UriSchemeHttps && DockSites.SameSite(app.HostName(), host.HostName())
            ? App.Origin + path : null;

    /// <summary>Where the pane starts: the app's page for a deep link <c>?at=</c> that passes §9, else the tab's address.</summary>
    public string Start(string url, string? at) => Start(url, at, App.Origin);

    private static string Start(string url, string? at, string origin) => DockRules.Path(at, origin) is { } path ? origin + path : url;

    /// <summary>The same for a tab whose app has to pair again (<see cref="DockApps.WasDocked"/>): a page at the tab's own address.</summary>
    public static string StartUnpaired(string url, string? at) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" ? Start(url, at, DockRules.Origin(address)) : url;
}
