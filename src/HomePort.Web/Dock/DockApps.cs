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
    [Decides]
    public string Origin { get; set; } = string.Empty;

    /// <summary>Granted capabilities, space-separated tokens (<c>theme navigate sections</c>).</summary>
    [Decides]
    public string Grants { get; set; } = string.Empty;

    /// <summary>Granted browser features for the iframe's <c>allow</c>, space-separated.</summary>
    [Decides]
    public string Permissions { get; set; } = string.Empty;

    /// <summary>Granted surfaces (<c>account.security admin.user</c>, protocol §8.3), space-separated; only with the <c>surfaces</c> capability.</summary>
    [Decides]
    public string Surfaces { get; set; } = string.Empty;

    /// <summary>
    /// Cards (<c>admin.user admin.group</c>) whose manage link waits until they're allowed (<see cref="DockHeldLinks"/>),
    /// space-separated. Empty for apps docked before HomePort kept this, so they keep every link they show.
    /// </summary>
    [Decides]
    public string HeldLinks { get; set; } = string.Empty;

    /// <summary>The same for those whose manage link has ever shown, so it never waits again. Empty until the next manifest for apps docked before this.</summary>
    [Decides]
    public string ShownLinks { get; set; } = string.Empty;

    /// <summary>Granted extra sandbox tokens (<c>allow-downloads allow-modals</c>), space-separated.</summary>
    [Decides]
    public string Sandbox { get; set; } = string.Empty;

    /// <summary>The app's base address its manifest is under, for "Check for updates".</summary>
    public string? ManifestBase { get; set; }

    /// <summary>The manifest as fetched at pairing (at most 64 KiB). HomePort uses only this, never a fresh copy.</summary>
    [Decides]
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

/// <summary>Whether a tab is docked, was, or nobody can tell (<see cref="DockApps.StateOf"/>), the strictest last.</summary>
internal enum DockState
{
    /// <summary>An ordinary tab.</summary>
    None,

    /// <summary>Not docked as it opens now, but there may be a pairing that counts again when it opens its app in a frame.</summary>
    Kept,

    Docked,

    /// <summary>Its app has to pair again (<see cref="DockApps.PairAgain"/>).</summary>
    Waits,

    /// <summary>The same, and its app stays on the gate until then.</summary>
    WaitsOnGate,

    /// <summary>The docked apps can't be read, and this may be one.</summary>
    Unknown,
}

/// <summary>A tab whose app has to pair again (<see cref="DockApps.PairAgain"/>).</summary>
public sealed class DockPairAgain
{
    /// <summary>The app's own name, empty when that can't be read.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>It was docked through the gate.</summary>
    public bool Gated { get; set; }

    /// <summary>It was docked through its own app on the gate, and the tab opens another address now. Never saved: it goes by the tab.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Moved { get; set; }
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

    /// <summary>Why a tab's app on the gate isn't changed or deleted now: the tab may be docked through it.</summary>
    internal const string GateStays = "The saved docked apps can't be read, and this tab may be docked through its app on the gate. That stays as it is until an Admin sets docking up again on the Tabs page.";

    /// <summary>The same once they can be read, for a tab whose app has to pair again.</summary>
    internal const string GateWaits = "This tab was docked through its app on the gate, which has to pair with HomePort again. Its app on the gate stays as it is until then. Pair it again or undock it on the Tabs page first.";

    /// <summary>Why a tab docked through its app on the gate can't be changed to one that has no use for it.</summary>
    internal const string GateKept = "This tab was docked through its app on the gate, and that only goes when you undock the tab. Do that first, in the tab editor, while the tab opens inside HomePort.";

    /// <summary>Why nothing can be docked or undocked now.</summary>
    internal const string CantBeRead = "The saved docked apps can't be read, so nothing is docked and this can't be changed. An Admin can repair that on the Tabs page.";

    public Dictionary<int, DockApp> Apps { get; set; } = [];

    /// <summary>
    /// Tabs whose app has to pair again, since what it had couldn't be read or came through the gate. Nothing is granted by it: it
    /// only says so to Admins, keeps the tab where it is, and keeps one from the gate there. Never for the app itself.
    /// </summary>
    public Dictionary<int, DockPairAgain> PairAgain { get; set; } = [];

    /// <summary>Nobody could tell which tabs were docked, so <see cref="PairAgain"/> has every one that opens in a frame.</summary>
    public bool PairAgainUnsure { get; set; }

    // Whether every entry says which tab it's for, while they can't all be read.
    private bool _tabsKnown;

    // Apps that don't say whether they came through the gate.
    private readonly HashSet<int> _gateUnknown = [];

    // While they can't be read: the apps on the gate. Null when that wasn't looked up.
    private List<GatedApp>? _gate;

    /// <summary>While they can't be read: nobody can tell which tabs were docked.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TabsUnknown => Damaged && !_tabsKnown;

    // What DockApp got in which release, oldest first. Every save writes all of them for every app, so an entry has those of the release
    // that wrote it and all older ones.
    internal static readonly string[][] Releases =
    [
        [
            nameof(DockApp.Origin), nameof(DockApp.Grants), nameof(DockApp.Permissions), nameof(DockApp.Sandbox), nameof(DockApp.ManifestBase), nameof(DockApp.Manifest),
            nameof(DockApp.ManifestFetched), nameof(DockApp.Paired), nameof(DockApp.PairedBy), nameof(DockApp.Manual), nameof(DockApp.WeakerIsolationAccepted),
            nameof(DockApp.LastCheck), nameof(DockApp.LastCheckAllowed),
        ],
        [nameof(DockApp.Surfaces)],
        [nameof(DockApp.Gated), nameof(DockApp.GatedPaused), nameof(DockApp.GatedChanged)],
        [nameof(DockApp.SectionIcons)],
        [nameof(DockApp.LastCheckLeftOut)],
        [nameof(DockApp.HeldLinks), nameof(DockApp.ShownLinks)],
    ];

    protected override bool IsWhole(JsonElement stored)
    {
        if (!Has(stored, nameof(Apps)) || new[] { nameof(Apps), nameof(PairAgain), nameof(PairAgainUnsure) }.Any(name => All(stored, name).Count() > 1))
        {
            return false;
        }

        // A tab that's there twice, 1 and 01 too, or an app with a part missing: nobody can tell what was allowed.
        return new[] { Last(stored, nameof(Apps)), Last(stored, nameof(PairAgain)) }.OfType<JsonElement>().All(HasEachTabOnce) &&
            SettingsJson.Fields(Last(stored, nameof(Apps))!.Value).All(app => HasItsParts(app.Value)) &&
            // Docked and waiting at once is only what a repair leaves of an app from the gate (KeepEntries), and that doesn't count as docked.
            PairAgain.All(again => Apps.GetValueOrDefault(again.Key) is null or { Gated: true, GatedChanged: true } && (again.Value.Gated || !Apps.ContainsKey(again.Key)));
    }

    private static bool HasEachTabOnce(JsonElement tabs)
    {
        var ids = SettingsJson.Fields(tabs).Select(tab => TabId(tab.Name)).ToList();
        return ids.Distinct().Count() == ids.Count;
    }

    // Nothing twice, nothing missing of what the first release always wrote, and no older part missing next to a newer one.
    private static bool HasItsParts(JsonElement app)
    {
        var names = SettingsJson.Fields(app).Select(field => field.Name).OfType<string>().ToList();
        var there = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newest = Array.FindLastIndex(Releases, release => release.Any(there.Contains));
        return there.Count == names.Count && Releases.Take(Math.Max(newest, 0) + 1).All(release => release.All(there.Contains));
    }

    // As reading them does.
    private static int? TabId(string? key) => int.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ? id : null;

    protected override void KeepEntries(JsonElement stored)
    {
        // Of a list that's there twice only the last one counts, whatever it is: an earlier one was never in use.
        var lists = All(stored, nameof(Apps)).ToList();
        _tabsKnown = lists is [{ ValueKind: JsonValueKind.Object }] && !IsLost(JsonNamingPolicy.CamelCase.ConvertName(nameof(PairAgain))) &&
            All(stored, nameof(PairAgain)).ToList() is [] or [{ ValueKind: JsonValueKind.Object }];
        Apps.Clear();
        if (lists.LastOrDefault() is not { ValueKind: JsonValueKind.Object } last)
        {
            return;
        }

        var earlier = lists.SkipLast(1).Where(list => list.ValueKind == JsonValueKind.Object).SelectMany(SettingsJson.Fields).Select(entry => TabId(entry.Name)).ToHashSet();
        var entries = SettingsJson.Fields(last).Select(entry => (Id: TabId(entry.Name), entry.Value, entry.Readable)).ToList();
        _tabsKnown &= entries.TrueForAll(entry => entry.Id is not null);
        var origins = entries.Select(entry => TextOf(entry.Value, nameof(DockApp.Origin))).OfType<string>().ToLookup(origin => origin, StringComparer.OrdinalIgnoreCase);
        foreach (var same in entries.Where(entry => entry.Id is not null).GroupBy(entry => entry.Id!.Value))
        {
            var (id, entry) = (same.Key, same.Last().Value);
            // Whole ones only, each tab and each app once: otherwise an app could come back with other rights than an Admin gave it.
            if (same.Count() == 1 && !earlier.Contains(id) && same.Single().Readable && entry.ValueKind == JsonValueKind.Object && HasItsParts(entry) &&
                SettingsStore.LostFields(entry.GetRawText(), typeof(DockApp)) is { Count: 0 } &&
                entry.Deserialize<DockApp>(JsonSerializerOptions.Web) is { Origin.Length: > 0 } app && origins[app.Origin].Count() == 1 &&
                DockManifest.FromSnapshot(app.Manifest, app.Origin) is { } manifest && (app.Gated || !PairAgain.ContainsKey(id)))
            {
                Apps[id] = app;
                if (app.Gated)
                {
                    // Nobody noted meanwhile whether the gate stopped or started serving it (DockGate.RecordRoutesAsync).
                    (app.GatedChanged, app.GatedPaused) = (true, true);
                    PairAgain[id] = new() { Name = manifest.Name, Gated = true };
                }

                continue;
            }

            var gated = same.SelectMany(twin => All(twin.Value, nameof(DockApp.Gated))).ToList();
            var before = PairAgain.GetValueOrDefault(id);
            PairAgain[id] = new()
            {
                Name = NameIn(entry) ?? before?.Name ?? string.Empty,
                Gated = before?.Gated == true || gated.Exists(value => value.ValueKind == JsonValueKind.True),
            };
            if (gated.Count == 0 || gated.Exists(value => value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            {
                _gateUnknown.Add(id);
            }
        }
    }

    private static IEnumerable<JsonElement> All(JsonElement settings, string property) => settings.ValueKind != JsonValueKind.Object ? []
        : SettingsJson.Fields(settings).Where(field => property.Equals(field.Name, StringComparison.OrdinalIgnoreCase)).Select(field => field.Value);

    private static JsonElement? Last(JsonElement settings, string property) => All(settings, property).Select(value => (JsonElement?)value).LastOrDefault();

    private static string? TextOf(JsonElement settings, string property) =>
        Last(settings, property) is { ValueKind: JsonValueKind.String } text && !SettingsJson.HasBrokenText(text) ? text.GetString() : null;

    // The app's own name in what's left of its entry.
    private static string? NameIn(JsonElement entry)
    {
        if (TextOf(entry, nameof(DockApp.Manifest)) is not { } manifest)
        {
            return null;
        }

        try
        {
            using var read = SettingsJson.Open(manifest);
            return TextOf(read.RootElement, "name") is { } name ? DockRules.Text(name, 40) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The docked apps, and in <see cref="PairAgain"/> also a tab that was docked through its own app on the gate and opens another
    /// address now, in a frame or not: that app stays there until an Admin pairs or undocks the tab. Not for saving: <see cref="UpdateAsync"/> reads its own.
    /// </summary>
    internal static async Task<DockApps> LoadAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        var apps = await LoadAsync(settings, cancellationToken);
        if (apps.Damaged)
        {
            apps._gate = await db.GatedApps.AsNoTracking().ToListAsync(cancellationToken);
        }

        if (apps.Apps.Where(entry => entry.Value.Gated).Select(entry => entry.Key).ToList() is { Count: > 0 } ids)
        {
            var tabs = await db.Tabs.AsNoTracking().Where(tab => ids.Contains(tab.Id) && db.GatedApps.Any(app => app.TabId == tab.Id)).ToListAsync(cancellationToken);
            foreach (var tab in tabs.Where(tab => !OpensIt(tab, apps.Apps[tab.Id])))
            {
                apps.PairAgain[tab.Id] = new() { Gated = true, Moved = true };
            }
        }

        return apps;
    }

    /// <summary>
    /// Whether <paramref name="tab"/> is docked, was, or nobody can tell: for everything that may be done with the tab or its app on the
    /// gate. Ask it of what <see cref="LoadAsync(HomePortDb, SettingsStore, CancellationToken)"/> read.
    /// </summary>
    internal DockState StateOf(Data.Tab tab)
    {
        if (Damaged)
        {
            return tab.Type == Data.TabType.Iframe || _gate?.Exists(app => Gate.Proxy.AppAddresses.Serves(app, tab)) != false ? DockState.Unknown : DockState.Kept;
        }

        if (PairAgain.TryGetValue(tab.Id, out var again))
        {
            return again.Gated ? DockState.WaitsOnGate : DockState.Waits;
        }

        return !Apps.TryGetValue(tab.Id, out var app) ? DockState.None : Applies(tab, app) ? DockState.Docked : DockState.Kept;
    }

    /// <summary>The same for <paramref name="app"/> on the gate: the strictest of the tabs it serves, <see cref="DockState.None"/> without any.</summary>
    internal static async Task<DockState> StateBehindAsync(HomePortDb db, SettingsStore settings, GatedApp app, CancellationToken cancellationToken)
    {
        var served = (await db.Tabs.AsNoTracking().ToListAsync(cancellationToken)).FindAll(tab => Gate.Proxy.AppAddresses.Serves(app, tab));
        return served.Count == 0 ? DockState.None : served.Max((await LoadAsync(db, settings, cancellationToken)).StateOf);
    }

    /// <summary>
    /// Why <paramref name="tab"/>'s own app on the gate can't go with a change of the tab, or null. It was docked through it, or may have
    /// been, and then only pairing again, undocking and deleting the tab take it away, whatever else changes.
    /// </summary>
    internal string? KeepsItsGate(Data.Tab tab) => StateOf(tab) switch
    {
        DockState.Unknown => GateStays,
        DockState.WaitsOnGate => GateWaits,
        _ => Apps.GetValueOrDefault(tab.Id) is { Gated: true } ? GateKept : null,
    };

    /// <summary>It's for an Admin to pair it again or not, so until then nothing about it changes without one.</summary>
    internal static bool IsForAdmin(DockState state) => state is DockState.Waits or DockState.WaitsOnGate or DockState.Unknown;

    /// <summary>
    /// The tabs the import leaves as they are: every one that isn't an ordinary tab (<see cref="StateOf"/>), and the ids of those that are
    /// gone but still have an entry.
    /// </summary>
    internal static async Task<IReadOnlySet<int>> ForImportAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var docks = await LoadAsync(db, new SettingsStore(db, TimeProvider.System), cancellationToken);
        var tabs = await db.Tabs.AsNoTracking().ToListAsync(cancellationToken);
        return tabs.Where(tab => docks.StateOf(tab) != DockState.None).Select(tab => tab.Id).Concat(docks.Apps.Keys).Concat(docks.PairAgain.Keys).ToHashSet();
    }

    /// <summary>
    /// The names of tabs that dock one app twice, by its address. HomePort allowed that before it docked each app once, and an Admin gave
    /// each tab what it has, so they stay docked and the Tabs page says so.
    /// </summary>
    internal List<(string Origin, List<string> Tabs)> Twice(IEnumerable<Data.Tab> tabs) =>
        [.. tabs.Where(tab => StateOf(tab) == DockState.Docked).GroupBy(tab => Apps[tab.Id].Origin).Where(same => same.Count() > 1)
            .Select(same => (same.Key, same.Select(tab => tab.Name).ToList()))];

    /// <summary>The docked apps, and while they can't be read, what's left of them for saying what happens to each tab.</summary>
    internal static async Task<DockApps> LeftAsync(HomePortDb db, SettingsStore settings, Hosting.HomePortOptions options, CancellationToken cancellationToken)
    {
        var apps = await LoadAsync(db, settings, cancellationToken);
        if (!apps.Damaged)
        {
            return apps;
        }

        var left = await settings.GetToRepairAsync<DockApps>(Section, cancellationToken);
        await left.SettleAsync(db, options, cancellationToken);
        return left;
    }

    /// <summary>
    /// Goes by the tabs and the gate for what the stored ones don't say: every tab in a frame may have been docked when nobody can
    /// tell, and one in a frame with an app of its own on the gate was docked through it, since nothing else makes one. Behind an app
    /// that somebody added on the Gate page, it counts as docked through that when nobody can tell whether it was.
    /// </summary>
    internal async Task SettleAsync(HomePortDb db, Hosting.HomePortOptions options, CancellationToken cancellationToken)
    {
        var tabs = await db.Tabs.AsNoTracking().ToListAsync(cancellationToken);
        var gate = await db.GatedApps.AsNoTracking().ToListAsync(cancellationToken);
        var own = gate.Where(app => app.TabId is not null).Select(app => app.TabId!.Value).ToHashSet();
        PairAgain = PairAgain.Where(entry => tabs.Exists(tab => tab.Id == entry.Key)).ToDictionary();
        foreach (var tab in tabs)
        {
            var frame = tab.Type == Data.TabType.Iframe;
            if (frame && Apps.TryGetValue(tab.Id, out var other) && !Applies(tab, other))
            {
                // It's for another address, so nobody can tell what this tab had.
                Apps.Remove(tab.Id);
                PairAgain[tab.Id] = new() { Gated = other.Gated };
            }

            if (TabsUnknown && frame && !Apps.ContainsKey(tab.Id) && DockSites.CouldDock(options, tab.Url))
            {
                PairAgain.TryAdd(tab.Id, new());
            }

            if (frame && own.Contains(tab.Id) && Apps.GetValueOrDefault(tab.Id) is not { Gated: true })
            {
                PairAgain.TryAdd(tab.Id, new() { Name = Apps.Remove(tab.Id, out var app) ? DockManifest.FromSnapshot(app.Manifest, app.Origin)?.Name ?? string.Empty : string.Empty });
            }

            if (PairAgain.TryGetValue(tab.Id, out var again))
            {
                again.Gated |= own.Contains(tab.Id) || ((TabsUnknown || _gateUnknown.Contains(tab.Id)) && gate.Exists(app => Gate.Proxy.AppAddresses.Serves(app, tab)));
            }
        }

        PairAgainUnsure = (PairAgainUnsure || TabsUnknown) && PairAgain.Values.Any(app => !app.Gated);
    }

    /// <summary>Who has to pair again, by the app's name, or the tab's and its address when that can't be read.</summary>
    internal List<(int TabId, string Name, bool Gated, bool Moved)> ToPairAgain(IEnumerable<Data.Tab> tabs) =>
        [.. tabs.Where(tab => PairAgain.TryGetValue(tab.Id, out var app) && (app.Gated || tab.Type == Data.TabType.Iframe)).Select(tab => (tab.Id,
            PairAgain[tab.Id].Name is { Length: > 0 } name ? name.Equals(tab.Name, StringComparison.OrdinalIgnoreCase) ? name : $"{name} (the tab {tab.Name})" : $"the tab {tab.Name} ({tab.Url})",
            PairAgain[tab.Id].Gated, PairAgain[tab.Id].Moved))];

    /// <summary>
    /// Was docked, or may have been, as far as anybody can tell now (<see cref="LeftAsync"/>): then it stays where docked tabs are and
    /// links to the app's pages (<c>?at=</c>) go on working, with nothing granted. Only for what's shown: <see cref="StateOf"/> says what
    /// may be done with it.
    /// </summary>
    internal bool WasDocked(Data.Tab tab) => tab.Type == Data.TabType.Iframe && tab.Url?.Contains('{', StringComparison.Ordinal) == false &&
        (PairAgain.ContainsKey(tab.Id) || (Damaged && Apps.GetValueOrDefault(tab.Id) is { } app && Applies(tab, app)));

    /// <summary>
    /// Was docked through the gate, however it opens now. Its app stays there, and it isn't shown in a frame, until it's paired again or
    /// an Admin undocks it.
    /// </summary>
    internal bool WasGated(int tabId) => PairAgain.GetValueOrDefault(tabId) is { Gated: true };

    /// <summary>It was, and it opens another address now (<see cref="DockPairAgain.Moved"/>).</summary>
    internal bool HasMoved(int tabId) => PairAgain.GetValueOrDefault(tabId) is { Moved: true };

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
    public static bool Applies(Data.Tab tab, DockApp app) => tab.Type == Data.TabType.Iframe && OpensIt(tab, app);

    // Its address, however the tab opens.
    private static bool OpensIt(Data.Tab tab, DockApp app) =>
        tab.Url is { } url && !url.Contains('{', StringComparison.Ordinal) &&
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

    // Paired again, or the tab is gone: nothing left to say about it.
    private async Task<bool> ForgetPairedAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        if (PairAgain.Count == 0)
        {
            // The last one went: the next time something can't be read says for itself what's known.
            var unsure = PairAgainUnsure;
            PairAgainUnsure = false;
            return unsure;
        }

        var ids = PairAgain.Keys.ToList();
        var existing = await db.Tabs.Where(t => ids.Contains(t.Id)).Select(t => t.Id).ToListAsync(cancellationToken);
        var over = ids.Where(id => !existing.Contains(id) || Apps.GetValueOrDefault(id) is { GatedChanged: false }).ToList();
        over.ForEach(id => PairAgain.Remove(id));
        PairAgainUnsure &= PairAgain.Values.Any(app => !app.Gated);
        return over.Count > 0;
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

            changed |= await apps.ForgetPairedAsync(db, cancellationToken);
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
