using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plans;

/// <summary>One field of an item, before and after a step: null where the item isn't there.</summary>
internal sealed record FieldChange(string Label, string? Before, string? After);

/// <summary>An item a step adds, changes or removes ("Tab", "Plex", "change"), with the fields that differ.</summary>
internal sealed record ItemChange(string Kind, string Name, string Action, IReadOnlyList<FieldChange> Fields);

/// <summary>An item a step touches: a tab, category or gated app by id, a menu order, the gate's LAN networks or HomePort's address settings.</summary>
internal sealed record ItemRef(string Kind, int Id)
{
    public const string Tab = "tab";
    public const string Category = "category";
    public const string App = "app";
    public const string TabOrder = "tab-order";
    public const string CategoryOrder = "category-order";
    public const string GateLan = "gate-lan";
    public const string Address = "address";
}

/// <summary>
/// An item as it is at one moment, its fields in people's words and the labels the admin pages use.
/// <see cref="Identity"/> is everything it is (as the API shows it), but its row id and order.
/// </summary>
internal sealed record Snapshot(ItemRef Key, string Kind, string Name, IReadOnlyList<(string Label, string Value)> Fields, string Identity);

/// <summary>
/// Reads what a plan's step touches, from HomePort's data at that moment, as the admin API shows it (tabs, categories,
/// gated apps, orders), so the approval page compares real values and never the agent's description of them.
/// </summary>
internal static class PlanSnapshots
{
    public const string None = "(none)";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The tab editor's and the gate page's words for each field; a field not listed isn't shown (ids, order, health).
    private static readonly Dictionary<string, string> TabLabels = new(StringComparer.Ordinal)
    {
        ["name"] = "Name", ["url"] = "Address", ["localUrl"] = "Address on the local network", ["image"] = "Icon", ["categoryId"] = "Category",
        ["opens"] = "Opens", ["group"] = "Who can see it", ["groupMax"] = "Hide it from groups above", ["addToAdmin"] = "Always show to admins and co-admins",
        ["enabled"] = "Enabled", ["default"] = "Open first when the portal opens", ["ping"] = "Show whether it's up or down", ["pingUrl"] = "Address to check",
        ["preload"] = "Load in the background at start-up", ["timeout"] = "When nobody uses it", ["timeoutMs"] = "After (minutes)",
        ["frameSecurity"] = "Security inside HomePort", ["sandbox"] = "Sandbox (custom)", ["allow"] = "Allowed features (custom)",
        ["referrerPolicy"] = "What the app is told about HomePort's address", ["owner"] = "Managed by", ["ownerRef"] = "Owner's id for it",
        ["gatedAppId"] = "App address on the gate", ["docked"] = "Docked",
    };

    private static readonly Dictionary<string, string> CategoryLabels = new(StringComparer.Ordinal)
    {
        ["name"] = "Name", ["image"] = "Icon", ["default"] = "New tabs go here", ["owner"] = "Managed by", ["ownerRef"] = "Owner's id for it",
    };

    private static readonly Dictionary<string, string> GateLabels = new(StringComparer.Ordinal)
    {
        ["whoGetsIn"] = "Who gets in", ["host"] = "Web address", ["upstream"] = "Where the app listens", ["mode"] = "Sign-in", ["group"] = "Group that gets in",
        ["allowUsers"] = "Also allow these users", ["allowGroups"] = "Also allow these groups", ["lanNetworks"] = "LAN networks for this app",
        ["signInPaths"] = "Paths that need sign-in", ["paths"] = "Path rules", ["headerRules"] = "Header rules", ["acceptAnyCertificate"] = "Accept any certificate from an https backend",
        ["allowLocalBackend"] = "Allow a local backend (loopback or link-local)", ["preserveHost"] = "Send the public host name to the app",
        ["passPortalCookies"] = "Pass the Organizr-compatible cookie to the app", ["hostOnlyCookie"] = "Use a cookie of this host only",
        ["framing"] = "Framing", ["extraFrameAncestors"] = "Other sites allowed to embed it", ["fixHttpRedirects"] = "Fix http:// redirects to https",
        ["showOnStartPage"] = "Show on the start page",
        ["identityHeaders"] = "Send who's signed in to the app (Remote-User headers)",
        ["injectBar"] = "HomePort bar", ["barStyle"] = "Bar style", ["forwardCookies"] = "Cookies the app gets", ["cookieAllowList"] = "Cookie names the app gets",
        ["activityTimeoutSeconds"] = "Idle timeout (seconds)", ["connectTimeoutSeconds"] = "Connect timeout (seconds)",
        ["maxRequestBodyMegabytes"] = "Upload limit (MB)", ["enabled"] = "Enabled", ["maintenance"] = "Maintenance (show a maintenance page)",
        ["maintenanceMessage"] = "Maintenance message", ["owner"] = "Managed by", ["ownerRef"] = "Owner's id for it",
    };

    /// <summary>
    /// The items <paramref name="step"/> touches, as they are now (<paramref name="createdId"/>: what a create step just
    /// added): its target; the tab or category whose default flag it takes, when it makes its own the default; a tab's
    /// app address on the gate; the apps an import names. Read before and after with the same identities, so a side effect
    /// on another record shows as that record's change.
    /// </summary>
    public static async Task<List<ItemRef>> TouchesAsync(AdminCall call, PlanStep step, int? createdId, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var id = step.Id ?? createdId;
        var takesDefault = step.Body is { ValueKind: JsonValueKind.Object } body &&
            body.EnumerateObject().Any(p => string.Equals(p.Name, "default", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.True);
        List<ItemRef> refs = [];
        switch (step.Op)
        {
            case PlanOps.TabCreate or PlanOps.TabUpdate or PlanOps.TabDelete:
                refs.AddRange(id is { } tabId ? [new(ItemRef.Tab, tabId)] : []);
                if (takesDefault)
                {
                    refs.AddRange((await db.Tabs.AsNoTracking().Where(t => t.IsDefault).OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(cancellationToken))
                        .Select(other => new ItemRef(ItemRef.Tab, other)));
                }

                if (id is { } linked)
                {
                    refs.AddRange((await db.GatedApps.AsNoTracking().Where(a => a.TabId == linked).OrderBy(a => a.Id).Select(a => a.Id).ToListAsync(cancellationToken))
                        .Select(app => new ItemRef(ItemRef.App, app)));
                }

                break;
            case PlanOps.CategoryCreate or PlanOps.CategoryUpdate or PlanOps.CategoryDelete:
                refs.AddRange(id is { } categoryId ? [new(ItemRef.Category, categoryId)] : []);
                // Deleting a category leaves its tabs Unsorted: they're part of the change.
                if (step.Op == PlanOps.CategoryDelete && await db.Categories.AsNoTracking().Where(c => c.Id == id).Select(c => (int?)c.CategoryId).FirstOrDefaultAsync(cancellationToken) is { } key)
                {
                    refs.AddRange((await db.Tabs.AsNoTracking().Where(t => t.CategoryId == key).OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(cancellationToken))
                        .Select(tab => new ItemRef(ItemRef.Tab, tab)));
                }

                if (takesDefault)
                {
                    refs.AddRange((await db.Categories.AsNoTracking().Where(c => c.IsDefault).OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(cancellationToken))
                        .Select(other => new ItemRef(ItemRef.Category, other)));
                }

                break;
            case PlanOps.TabOrder:
                refs.Add(new(ItemRef.TabOrder, 0));
                break;
            case PlanOps.CategoryOrder:
                refs.Add(new(ItemRef.CategoryOrder, 0));
                break;
            case PlanOps.GateAppUpdate:
                refs.Add(new(ItemRef.App, id ?? 0));
                break;
            case PlanOps.GateAppDelete:
                refs.Add(new(ItemRef.App, id ?? 0));
                // An app made for a tab gives the tab its own address back: the tab is part of the change.
                if (await db.GatedApps.AsNoTracking().Where(a => a.Id == id).Select(a => a.TabId).FirstOrDefaultAsync(cancellationToken) is { } linkedTab)
                {
                    refs.Add(new(ItemRef.Tab, linkedTab));
                }

                break;
            case PlanOps.AddressUpdate:
                refs.Add(new(ItemRef.Address, 0));
                break;
            default:
                var (file, _) = GateImport.Read(step.BodyText);
                refs.AddRange((await ImportedAppsAsync(call, file, cancellationToken)).Select(n => n.Value).OfType<int>().Select(appId => new ItemRef(ItemRef.App, appId)));
                if (file?.LanNetworks is not null)
                {
                    refs.Add(new(ItemRef.GateLan, 0));
                    // Replacing the gate's LAN networks changes who gets into every app that has none of its own.
                    var apps = await db.GatedApps.AsNoTracking().OrderBy(a => a.Id).Select(a => new { a.Id, a.LanCidrs }).ToListAsync(cancellationToken);
                    refs.AddRange(apps.Where(a => a.LanCidrs.Count == 0).Select(a => new ItemRef(ItemRef.App, a.Id)));
                }

                break;
        }

        return [.. refs.Distinct()];
    }

    /// <summary>
    /// The items <paramref name="refs"/> names, as they are now; one that isn't there is left out.
    /// <paramref name="created"/> are the categories (row ids) earlier steps of this run added: their keys are given out
    /// as they're made, so a category stands in an identity by its name when this plan made it, else by its row.
    /// </summary>
    public static async Task<List<Snapshot>> ReadAsync(AdminCall call, IEnumerable<ItemRef> refs, IReadOnlySet<int> created, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var names = await NamesAsync(call, cancellationToken);
        List<Snapshot> found = [];
        foreach (var item in refs)
        {
            switch (item.Kind)
            {
                case ItemRef.Tab when await TabsApiEndpoints.ViewAsync(call, item.Id, cancellationToken) is { } tab:
                    var home = names.CategoryRows.GetValueOrDefault(tab.CategoryId);
                    var inCategory = home is null ? "none" : created.Contains(home.Value) ? "new:" + names.Categories[tab.CategoryId] : "row:" + home;
                    // The frame it gets in effect too (Compatible follows the portal-wide settings), and its Dock pairing, kept or in
                    // use: what the docked app may ask of HomePort.
                    var row = await db.Tabs.AsNoTracking().FirstAsync(t => t.Id == item.Id, cancellationToken);
                    var paired = names.Docks.Apps.GetValueOrDefault(item.Id);
                    var frame = FrameInEffect(row, paired, names.Portal);
                    var dock = paired is null ? null : new
                    {
                        paired.Origin, paired.Grants, paired.Permissions, paired.Sandbox, paired.ManifestBase, paired.WeakerIsolationAccepted,
                        manifest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(paired.Manifest))),
                    };
                    var grants = paired is null ? null : string.Join("; ", new[] { paired.Grants, Dock.DockRules.Join(Dock.DockGrants.Known(Dock.DockRules.Tokens(paired.Permissions), Dock.DockGrants.Permissions)) }.Where(g => !string.IsNullOrWhiteSpace(g)));
                    found.Add(Read(item, "Tab", tab.Name, tab, new { tab = tab with { Id = 0, Order = 0, CategoryId = 0 }, inCategory, frame, dock }, TabLabels, names,
                        [
                            // What the app may really do in its frame: Compatible's comes from the portal-wide settings.
                            (FrameSandbox, frame.Sandbox switch { null => "Not sandboxed: the app may do anything", "" => "Sandboxed: nothing allowed", var tokens => tokens }),
                            (FrameAllow, string.IsNullOrEmpty(frame.Allow) ? "No extra features" : frame.Allow),
                            (FrameReferrer, frame.ReferrerPolicy ?? "Browser default (sends HomePort's address)"),
                            .. grants is null ? [] : new[] { (DockGrants, grants.Length > 0 ? grants : None) },
                        ]));
                    break;
                case ItemRef.Category when await CategoriesApiEndpoints.ViewAsync(db, item.Id, cancellationToken) is { } category:
                    var key = created.Contains(category.Id) ? 0 : category.CategoryId;
                    found.Add(Read(item, "Category", category.Name, category, category with { Id = 0, Order = 0, CategoryId = key }, CategoryLabels, names));
                    break;
                case ItemRef.App when await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == item.Id, cancellationToken) is { } app:
                    // Allowed people by account as well as by name (a name given to someone else since is a different grant), and
                    // the LAN networks in effect in full (an app without its own takes the gate's; "who gets in" names only a few).
                    var view = GateApiEndpoints.View(app, names.Gate);
                    List<string> lanInEffect = app.LanCidrs.Count > 0 ? [.. app.LanCidrs] : [.. names.Gate.GateLan.Select(n => n.ToString())];
                    var identity = new { app = view with { Id = 0, Health = null }, users = app.AllowedUserIds, lan = lanInEffect };
                    found.Add(Read(item, "Gated app", app.Host, view, identity, GateLabels, names,
                        (LanInEffect, lanInEffect.Count == 0 ? None : string.Join(", ", lanInEffect))));
                    break;
                case ItemRef.TabOrder:
                    var tabs = await db.Tabs.AsNoTracking().OrderBy(t => t.Order).ThenBy(t => t.Id).Select(t => t.Name).ToListAsync(cancellationToken);
                    found.Add(new(item, "Menu", "tab order", [("Order", Numbered(tabs))], AdminApi.ETags.For(tabs)));
                    break;
                case ItemRef.CategoryOrder:
                    var categories = await db.Categories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).Select(c => c.Name).ToListAsync(cancellationToken);
                    found.Add(new(item, "Menu", "category order", [("Order", Numbered(categories))], AdminApi.ETags.For(categories)));
                    break;
                case ItemRef.GateLan:
                    var gate = await new SettingsStore(db, call.Time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
                    var lan = gate.LanNetworks.Count == 0 ? None : string.Join(", ", gate.LanNetworks);
                    found.Add(new(item, "Gate", "settings", [("LAN networks", lan)], lan));
                    break;
                case ItemRef.Address:
                    found.Add(new(item, HomePortItem, "address and network settings", await AddressFieldsAsync(call, cancellationToken), await AddressIdentityAsync(call, settled: false, cancellationToken)));
                    break;
            }
        }

        return found;
    }

    // The values in use, with the page's labels.
    private static async Task<List<(string, string)>> AddressFieldsAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var settings = (await call.Services.GetRequiredService<AddressChanges>().ReadAsync(call.Db, cancellationToken)).Settings;
        var values = AddressSnapshot.From(call.Services.GetRequiredService<HomePortOptions>().Compose, settings).Snapshot;
        var saved = settings.Saved;
        return
        [
            ("Public address", Value(values.PublicUrl, saved.PublicUrl)),
            ("Trusted proxies", Value(string.Join("\n", values.TrustedProxyNetworks), saved.TrustedProxyNetworks)),
            ("Sites that may show HomePort", Value(string.Join("\n", values.FrameAncestors), saved.FrameAncestors)),
            ("Cookie domain", Value(values.CookieDomain, saved.CookieDomain)),
            ("Additional names", Value(string.Join("\n", values.AdditionalHosts), saved.AdditionalHosts)),
        ];

        static string Value(string? value, object? saved) => (string.IsNullOrEmpty(value) ? None : value) + (saved is null ? FromCompose : string.Empty);
    }

    private const string HomePortItem = "HomePort";
    private const string FromCompose = " (from Compose)";

    /// <summary>For an address setting whose value stays and only comes from elsewhere: that value, and whether it's saved from now on.</summary>
    public static (string Value, bool Saved)? OnlySource(ItemChange item, FieldChange field) =>
        item.Kind != HomePortItem || field is not { Before: { } before, After: { } after } ? null
        : before == after + FromCompose ? (after, true)
        : after == before + FromCompose ? (before, false)
        : null;

    /// <summary>What a change is about: "tab", or "HomePort's" before "address and network settings".</summary>
    public static string KindWords(ItemChange item) => item.Kind == HomePortItem ? "HomePort's" : item.Kind.ToLowerInvariant();

    /// <summary>
    /// The address settings as they are saved, over the Compose values: never the waiting change's own id or end, which a
    /// second run wouldn't repeat.
    /// </summary>
    /// <param name="settled">Without a change that's waiting, which isn't what a plan starts from.</param>
    public static async Task<string> AddressIdentityAsync(AdminCall call, bool settled, CancellationToken cancellationToken)
    {
        var settings = (await call.Services.GetRequiredService<AddressChanges>().ReadAsync(call.Db, cancellationToken)).Settings;
        return AdminApi.ETags.For(new { saved = settled ? settings.Settled : settings.Saved, compose = call.Services.GetRequiredService<HomePortOptions>().Compose });
    }

    /// <summary>
    /// What a step found and left behind, as one fingerprint: every touched item before and after, as the API shows it,
    /// ids and menu order aside (a new row's id may differ). Kept when the plan is made; approving refuses a plan whose
    /// steps would now find or leave anything different, such as a new tab picking up a default group that changed since,
    /// or a deleted tab's app address that was changed since.
    /// </summary>
    public static string Outcome(IEnumerable<Snapshot> before, IEnumerable<Snapshot> after) =>
        AdminApi.ETags.For(new { before = before.Select(s => s.Identity).ToList(), after = after.Select(s => s.Identity).ToList() });

    /// <summary>The apps an import file names, by host in the file's order, with the id of the one there now (or null), in one query.</summary>
    public static async Task<List<KeyValuePair<string, int?>>> ImportedAppsAsync(AdminCall call, GateImportFile? file, CancellationToken cancellationToken)
    {
        var hosts = (file?.Apps ?? []).Select(a => GateRules.NormalizeAppHost(a.Host)).OfType<string>().Distinct().ToList();
        var ids = await call.Db.GatedApps.AsNoTracking().Where(a => hosts.Contains(a.Host) && a.PathPrefix == null)
            .Select(a => new { a.Host, a.Id }).ToListAsync(cancellationToken);
        return [.. hosts.Select(host => new KeyValuePair<string, int?>(host, ids.FirstOrDefault(a => a.Host == host)?.Id))];
    }

    /// <summary>A gated app's LAN networks in effect, shown with any change to the app, as who gets in may depend on them.</summary>
    private const string LanInEffect = "LAN networks in effect";

    /// <summary>
    /// The frame a tab gets in the portal, worked out as the portal does (PortalMenu.FrameFor): a docked tab's comes from
    /// its Dock grants, any other from its preset (Compatible from the portal-wide settings).
    /// </summary>
    private static FramePolicy FrameInEffect(Tab tab, Dock.DockApp? paired, PortalSettings portal) =>
        tab.Type == TabType.Iframe && paired is not null && Dock.DockApps.Applies(tab, paired) &&
        Dock.DockManifest.FromSnapshot(paired.Manifest, paired.Origin) is { } manifest
            ? new Dock.DockedTab(paired, manifest).Frame
            : FramePolicy.For(tab, portal);

    private const string FrameSandbox = "Sandbox in effect";
    private const string FrameAllow = "Allowed features in effect";
    private const string FrameReferrer = "Referrer policy in effect";

    /// <summary>What a paired Dock app may ask of HomePort, shown with any change to its tab.</summary>
    private const string DockGrants = "Dock pairing grants";

    /// <summary>
    /// A name in a comma-separated list, quoted (with its quotes and backslashes escaped) when it holds a comma or a quote,
    /// so ["a, b", "c"], ["a", "b, c"] and ["\"a", "b\""] never read the same.
    /// </summary>
    private static string Listed(string name) =>
        name.AsSpan().IndexOfAny(",\"\\") >= 0 ? "\"" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"" : name;

    /// <summary>A list one per line, numbered, so names with commas in them can't run together.</summary>
    private static string Numbered(List<string> names) =>
        names.Count == 0 ? None : string.Join("\n", names.Select((name, index) => $"{index + 1}. {name}"));

    /// <summary>The items that differ between <paramref name="before"/> and <paramref name="after"/>, and how.</summary>
    public static List<ItemChange> Diff(IReadOnlyList<Snapshot> before, IReadOnlyList<Snapshot> after)
    {
        var changes = new List<ItemChange>();
        foreach (var key in before.Select(s => s.Key).Concat(after.Select(s => s.Key)).Distinct())
        {
            var was = before.FirstOrDefault(s => s.Key == key);
            var now = after.FirstOrDefault(s => s.Key == key);
            if (was is null)
            {
                changes.Add(new(now!.Kind, now.Name, "add", [.. now.Fields.Where(f => f.Value != None).Select(f => new FieldChange(f.Label, null, f.Value))]));
            }
            else if (now is null)
            {
                changes.Add(new(was.Kind, was.Name, "remove", [.. was.Fields.Select(f => new FieldChange(f.Label, f.Value, null))]));
            }
            else
            {
                var fields = now.Fields.Select(f => new FieldChange(f.Label, was.Fields.FirstOrDefault(w => w.Label == f.Label).Value, f.Value)).ToList();
                var differ = fields.Where(f => f.Before != f.After).ToList();
                // Changed underneath what's shown (an account behind the same name): then every field, rather than nothing.
                if (differ.Count > 0 || was.Identity != now.Identity)
                {
                    List<FieldChange> shown = differ.Count > 0 ? [.. differ, .. fields.Where(f => f.Label is LanInEffect or DockGrants && f.Before == f.After)] : fields;
                    changes.Add(new(was.Kind, was.Name, "change", shown));
                }
            }
        }

        return changes;
    }

    /// <summary>Group and category names, and what a gated app's view needs, for values in words.</summary>
    private sealed record Names(
        Dictionary<int, string> Groups, Dictionary<int, string> Categories, Dictionary<int, int?> CategoryRows, GateApiEndpoints.ViewContext Gate,
        PortalSettings Portal, Dock.DockApps Docks);

    private static async Task<Names> NamesAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var categories = await call.Db.Categories.AsNoTracking().Select(c => new { c.Id, c.CategoryId, c.Name }).ToListAsync(cancellationToken);
        return new(
            await call.Db.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, cancellationToken),
            categories.ToDictionary(c => c.CategoryId, c => c.Name),
            categories.ToDictionary(c => c.CategoryId, c => (int?)c.Id),
            await GateApiEndpoints.ContextAsync(call, cancellationToken),
            await new SettingsStore(call.Db, call.Time).GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken),
            await Dock.DockApps.LoadAsync(new SettingsStore(call.Db, call.Time), cancellationToken));
    }

    private static Snapshot Read<T>(
        ItemRef key, string kind, string name, T view, object identity, Dictionary<string, string> labels, Names names, params IEnumerable<(string, string)> extra)
    {
        var element = JsonSerializer.SerializeToElement(view, Json);
        var fields = new List<(string, string)>();
        foreach (var (field, label) in labels)
        {
            if (element.TryGetProperty(field, out var value))
            {
                fields.Add((label, Words(kind, field, value, names)));
            }
        }

        fields.AddRange(extra);
        return new(key, kind, name, fields, AdminApi.ETags.For(identity));
    }

    private static string Words(string kind, string field, JsonElement value, Names names)
    {
        string Group(JsonElement level) => level.TryGetInt32(out var id) ? names.Groups.GetValueOrDefault(id, "group " + level.GetRawText()) : level.GetRawText();

        return (kind, field, value.ValueKind) switch
        {
            (_, _, JsonValueKind.Null) => None,
            // A tab's group is the least privileged one that sees it: that group and every more privileged one.
            ("Tab", "group", JsonValueKind.Number) => Group(value) + " and up",
            ("Tab", "groupMax", JsonValueKind.Number) or ("Gated app", "group", JsonValueKind.Number) => Group(value),
            ("Gated app", "allowGroups", JsonValueKind.Array) => value.GetArrayLength() == 0 ? None : string.Join(", ", value.EnumerateArray().Select(Group).Select(Listed)),
            ("Gated app", "headerRules", JsonValueKind.Array) => Numbered([.. value.Deserialize<List<GateImportHeader>>(Json)!.Select(rule => GateHeaderRules.Describe(new GateHeaderRule
            {
                Direction = GateHeaderRules.ParseDirection(rule.On)!.Value, Action = GateHeaderRules.ParseAction(rule.Action)!.Value,
                Name = rule.Name!, Value = rule.Value, Secret = rule.Secret,
            }))]),
            // A category that isn't there (any more) shows its tabs as Unsorted, as the portal does.
            ("Tab", "categoryId", JsonValueKind.Number) => names.Categories.GetValueOrDefault(value.GetInt32(), CategoryRules.UnsortedName),
            ("Tab", "timeoutMs", JsonValueKind.Number) => Math.Round(value.GetInt32() / 60000.0, 2).ToString(CultureInfo.InvariantCulture),
            ("Tab", "opens", JsonValueKind.String) => value.GetString() switch
            {
                "portal" => "Inside HomePort",
                "new-window" => "In a new window",
                "this-window" => "In this window, with a HomePort bar",
                "homeport-page" => "A HomePort page",
                var other => other ?? None,
            },
            (_, _, JsonValueKind.True) => "On",
            (_, _, JsonValueKind.False) => "Off",
            (_, _, JsonValueKind.String) => string.IsNullOrEmpty(value.GetString()) ? None : value.GetString()!,
            (_, _, JsonValueKind.Array) => value.GetArrayLength() == 0 ? None : string.Join(", ", value.EnumerateArray().Select(item => item.ValueKind switch
            {
                JsonValueKind.String => Listed(item.GetString()!),
                JsonValueKind.Object => string.Join(" ", item.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Value.ToString())),
                _ => item.GetRawText(),
            })),
            _ => value.GetRawText(),
        };
    }
}
