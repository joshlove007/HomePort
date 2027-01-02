using System.Data;
using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>
/// A tab docked with a Dock app: what the admin granted at pairing and the manifest snapshot taken then. The tab keeps
/// its own name, icon and visibility; this only adds the Dock side.
/// </summary>
public sealed class DockApp
{
    /// <summary>The app's origin (<c>https://ship.example.com</c>), lowercase, default port left out.</summary>
    public string Origin { get; set; } = string.Empty;

    /// <summary>Granted capabilities, space-separated tokens (<c>theme navigate sections</c>).</summary>
    public string Grants { get; set; } = string.Empty;

    /// <summary>Granted browser features for the iframe's <c>allow</c>, space-separated.</summary>
    public string Permissions { get; set; } = string.Empty;

    /// <summary>Granted surfaces (<c>account.security admin.user</c>, protocol §8.3), space-separated; only with the <c>surfaces</c> capability.</summary>
    public string Surfaces { get; set; } = string.Empty;

    /// <summary>
    /// Cards (<c>admin.user admin.group</c>) whose manage link waits until they're allowed (<see cref="DockHeldLinks"/>),
    /// space-separated. Empty for apps docked before HomePort kept this, so they keep every link they show.
    /// </summary>
    public string HeldLinks { get; set; } = string.Empty;

    /// <summary>The same for those whose manage link has ever shown, so it never waits again. Empty until the next manifest for apps docked before this.</summary>
    public string ShownLinks { get; set; } = string.Empty;

    /// <summary>Granted extra sandbox tokens (<c>allow-downloads allow-modals</c>), space-separated.</summary>
    public string Sandbox { get; set; } = string.Empty;

    /// <summary>The app's base address its manifest is under, for "Check for updates".</summary>
    public string? ManifestBase { get; set; }

    /// <summary>The manifest as fetched at pairing (at most 64 KiB). HomePort uses only this, never a fresh copy.</summary>
    public string Manifest { get; set; } = string.Empty;

    public DateTime ManifestFetched { get; set; }

    /// <summary>HomePort's own copies of the section icons, by section id: file names in <c>images/tabs</c> (<see cref="DockIcons"/>).</summary>
    public Dictionary<string, string> SectionIcons { get; set; } = [];

    public DateTime Paired { get; set; }

    public string? PairedBy { get; set; }

    /// <summary>Paired without the app's pairing page: its admin added HomePort by hand (protocol §10.8).</summary>
    public bool Manual { get; set; }

    public bool Gated { get; set; }

    /// <summary>Gated docking is paused while its gate or proof no longer matches.</summary>
    public bool GatedPaused { get; set; }

    /// <summary>A different public proof or gate status means this trust level must be paired again.</summary>
    public bool GatedChanged { get; set; }

    /// <summary>The admin accepted at pairing that a HomePort sign-in cookie reaches the app's host (protocol §13.5).</summary>
    public bool WeakerIsolationAccepted { get; set; }

    /// <summary>The last framing check, and whether the app allowed HomePort then.</summary>
    public DateTime? LastCheck { get; set; }

    public bool LastCheckAllowed { get; set; }

    /// <summary>At that check the app's own page left HomePort out (<see cref="DockFetch.ForgotAsync"/>): it doesn't know HomePort any more. Any other refusal doesn't say that.</summary>
    public bool LastCheckLeftOut { get; set; }
}

/// <summary>
/// The docked tabs, by tab id, in the settings section <see cref="Section"/> (a handful of apps, so no table of their
/// own). An entry only counts while its tab exists and still opens the entry's origin; every change drops entries whose
/// tab is gone, so one can't outlive its tab.
/// <para>While one of them can't be read nothing is docked: the tabs stay, as ordinary ones. What's stored stays too, until an Admin
/// sets docking up again on the Tabs page.</para>
/// </summary>
public sealed class DockApps : ReadableWhenDamaged
{
    public const string Section = "tabs.dock";

    /// <summary>Why nothing can be docked or undocked now.</summary>
    internal const string CantBeRead = "The saved docked apps can't be read, so nothing is docked and this can't be changed. An Admin can repair that on the Tabs page.";

    public Dictionary<int, DockApp> Apps { get; set; } = [];

    protected override bool IsWhole(JsonElement stored) => Has(stored, nameof(Apps));

    protected override void KeepEntries(JsonElement stored)
    {
        foreach (var field in stored.EnumerateObject().Where(field => field.Name.Equals(nameof(Apps), StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.Object))
        {
            foreach (var entry in field.Value.EnumerateObject())
            {
                // Whole ones only: an app with a part missing could come back with other rights than an Admin gave it.
                if (int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && entry.Value.ValueKind == JsonValueKind.Object &&
                    SettingsStore.LostFields(entry.Value.GetRawText(), typeof(DockApp)) is { Count: 0 } && entry.Value.Deserialize<DockApp>(JsonSerializerOptions.Web) is { Origin.Length: > 0 } app)
                {
                    Apps[id] = app;
                }
            }
        }

        // Nobody noted meanwhile whether the gate stopped or started serving them (DockGate.RecordRoutesAsync).
        foreach (var app in Apps.Values.Where(app => app.Gated))
        {
            (app.GatedChanged, app.GatedPaused) = (true, true);
        }
    }

    public static Task<DockApps> LoadAsync(SettingsStore settings, CancellationToken cancellationToken) =>
        settings.GetAsync<DockApps>(Section, cancellationToken);

    public static async Task<DockApp?> FindAsync(SettingsStore settings, int tabId, CancellationToken cancellationToken) =>
        (await LoadAsync(settings, cancellationToken)).Apps.GetValueOrDefault(tabId);

    /// <summary>
    /// <paramref name="url"/> for a link that leaves HomePort: with <see cref="DockRules.Standalone"/> when it opens a docked
    /// app, else as it is. Any page of the app counts, not only the tab's: its origin and, when its manifest was found under
    /// a path (<c>/ship/</c>), that path too, because another app may share the origin.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(url))]
    internal string? Outside(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is ("http" or "https") && DockRules.Origin(address) is { } origin &&
        Apps.Values.Any(app => app.Origin == origin && IsUnder(address, app.ManifestBase)) ? DockRules.Standalone(url!) : url;

    // By whole segments: /ship and /ship/people are under /ship/, /shipping isn't.
    private static bool IsUnder(Uri address, string? manifestBase) =>
        !Uri.TryCreate(manifestBase, UriKind.Absolute, out var root) ||
        $"{address.AbsolutePath}/".StartsWith($"{root.AbsolutePath.TrimEnd('/')}/", StringComparison.Ordinal);

    /// <summary><see cref="Outside"/> for one link.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(url))]
    internal static async Task<string?> OutsideAsync(SettingsStore settings, string? url, CancellationToken cancellationToken) =>
        url is null ? null : (await LoadAsync(settings, cancellationToken)).Outside(url);

    /// <summary>
    /// Whether <paramref name="app"/> still applies to <paramref name="tab"/>: an iframe tab whose stored address has no
    /// URL variables and opens the entry's origin. Anything else (an address changed elsewhere, say) isn't docked, in
    /// the portal, the editor and the list alike.
    /// </summary>
    public static bool Applies(Data.Tab tab, DockApp app) =>
        tab.Type == Data.TabType.Iframe && tab.Url is { } url && !url.Contains('{', StringComparison.Ordinal) &&
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var address) && DockRules.Origin(address) == app.Origin;

    /// <summary>
    /// Why <paramref name="manifest"/> can't be docked in tab <paramref name="tabId"/> (0 for a new one), or null: HomePort
    /// docks one app per origin, in one tab (protocol §10). Another tab may already dock that origin, or this tab may dock
    /// another app there (another id or base address).
    /// </summary>
    internal static async Task<string?> ConflictAsync(HomePortDb db, SettingsStore settings, DockManifest manifest, int tabId, CancellationToken cancellationToken)
    {
        var apps = await LoadAsync(settings, cancellationToken);
        if (apps.Damaged)
        {
            return CantBeRead;
        }

        var ids = apps.Apps.Where(entry => entry.Value.Origin == manifest.Origin).Select(entry => entry.Key).ToList();
        var tabs = await db.Tabs.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync(cancellationToken);
        foreach (var tab in tabs.Where(t => Applies(t, apps.Apps[t.Id])))
        {
            if (tab.Id != tabId)
            {
                return $"{manifest.Origin} is already docked as the tab {tab.Name}. HomePort docks each app once, so edit that tab instead.";
            }

            var docked = apps.Apps[tab.Id];
            if (DockManifest.FromSnapshot(docked.Manifest, docked.Origin) is { } snapshot &&
                (snapshot.Id != manifest.Id || (docked.ManifestBase is not null && manifest.Base is not null && docked.ManifestBase != manifest.Base)))
            {
                return $"This tab docks another app at {manifest.Origin} ({snapshot.Name}). Undock it first.";
            }
        }

        return null;
    }

    /// <summary>Drops a deleted tab's entry.</summary>
    internal static Task ForgetAsync(HomePortDb db, SettingsStore settings, int tabId, CancellationToken cancellationToken) =>
        UpdateAsync(db, settings, apps => Task.FromResult(apps.Apps.Remove(tabId)), cancellationToken);

    /// <summary>
    /// Reads the section, applies <paramref name="change"/> (true when it changed something), drops entries of tabs that
    /// no longer exist and saves, in a write transaction taken before the read (as <c>TabFrameHints</c> does), or in the
    /// caller's when there is one. While they can't be read there's nothing to change, so what's stored stays.
    /// </summary>
    internal static async Task UpdateAsync(HomePortDb db, SettingsStore settings, Func<DockApps, Task<bool>> change, CancellationToken cancellationToken)
    {
        var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        await using (own)
        {
            var apps = await LoadAsync(settings, cancellationToken);
            var changed = await change(apps);
            var ids = apps.Apps.Keys.ToList();
            var existing = await db.Tabs.Where(t => ids.Contains(t.Id)).Select(t => t.Id).ToListAsync(cancellationToken);
            foreach (var gone in ids.Except(existing))
            {
                changed |= apps.Apps.Remove(gone);
            }

            if (changed)
            {
                await settings.SaveAsync(Section, apps, cancellationToken);
            }

            if (own is not null)
            {
                await own.CommitAsync(cancellationToken);
            }
        }
    }
}
