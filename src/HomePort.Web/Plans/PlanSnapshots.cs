using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plans;

/// <summary>One field of an item, before and after a step: null where the item isn't there.</summary>
internal sealed record FieldChange(string Label, string? Before, string? After);

/// <summary>An item a step adds, changes or removes ("Tab", "Plex", "change"), with the fields that differ.</summary>
internal sealed record ItemChange(string Kind, string Name, string Action, IReadOnlyList<FieldChange> Fields);

/// <summary>An item as it is at one moment, its fields in people's words and the labels the admin pages use.</summary>
internal sealed record Snapshot(string Key, string Kind, string Name, IReadOnlyList<(string Label, string Value)> Fields);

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
        ["whoGetsIn"] = "Who gets in", ["host"] = "Host", ["upstream"] = "Backend URL", ["mode"] = "Mode", ["group"] = "Who may open it",
        ["allowUsers"] = "Also allow these users", ["allowGroups"] = "Also allow these groups", ["lanNetworks"] = "LAN networks for this app",
        ["signInPaths"] = "Paths that need sign-in", ["paths"] = "Path rules", ["acceptAnyCertificate"] = "Accept any certificate from an https backend",
        ["allowLocalBackend"] = "Allow a local backend (loopback or link-local)", ["preserveHost"] = "Send the public host name to the app",
        ["passPortalCookies"] = "Pass the Organizr-compatible cookie to the app", ["hostOnlyCookie"] = "Use a cookie of this host only",
        ["framing"] = "Framing", ["extraFrameAncestors"] = "Other sites allowed to embed it", ["fixHttpRedirects"] = "Fix http:// redirects to https",
        ["injectBar"] = "HomePort bar", ["barStyle"] = "Bar style", ["forwardCookies"] = "Cookies the app gets", ["cookieAllowList"] = "Cookie names the app gets",
        ["activityTimeoutSeconds"] = "Idle timeout (seconds)", ["connectTimeoutSeconds"] = "Connect timeout (seconds)",
        ["maxRequestBodyMegabytes"] = "Upload limit (MB)", ["enabled"] = "Enabled", ["maintenance"] = "Maintenance (show a maintenance page)",
        ["maintenanceMessage"] = "Maintenance message", ["owner"] = "Managed by", ["ownerRef"] = "Owner's id for it",
    };

    /// <summary>What <paramref name="step"/> touches as it is now; <paramref name="createdId"/> is what a create step just added.</summary>
    public static async Task<List<Snapshot>> ReadAsync(AdminCall call, PlanStep step, int? createdId, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var names = await NamesAsync(call, cancellationToken);
        var id = step.Id ?? createdId;
        switch (step.Op)
        {
            case PlanOps.TabCreate or PlanOps.TabUpdate or PlanOps.TabDelete:
                return id is { } tabId && await TabsApiEndpoints.ViewAsync(call, tabId, cancellationToken) is { } tab
                    ? [Read("tab:" + tab.Id, "Tab", tab.Name, tab, TabLabels, names)]
                    : [];
            case PlanOps.CategoryCreate or PlanOps.CategoryUpdate or PlanOps.CategoryDelete:
                return id is { } categoryId && await CategoriesApiEndpoints.ViewAsync(db, categoryId, cancellationToken) is { } category
                    ? [Read("category:" + category.Id, "Category", category.Name, category, CategoryLabels, names)]
                    : [];
            case PlanOps.TabOrder:
                var tabs = await db.Tabs.AsNoTracking().OrderBy(t => t.Order).ThenBy(t => t.Id).Select(t => t.Name).ToListAsync(cancellationToken);
                return [new("tab-order", "Menu", "tab order", [("Order", string.Join(", ", tabs))])];
            case PlanOps.CategoryOrder:
                var categories = await db.Categories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).Select(c => c.Name).ToListAsync(cancellationToken);
                return [new("category-order", "Menu", "category order", [("Order", string.Join(", ", categories))])];
            case PlanOps.GateAppUpdate:
                return id is { } appId && await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, cancellationToken) is { } app
                    ? [Read("app:" + app.Id, "Gated app", app.Host, GateApiEndpoints.View(app, names.Gate), GateLabels, names)]
                    : [];
            default:
                var (file, _) = GateImport.Read(step.BodyText);
                List<Snapshot> found = [];
                foreach (var host in (file?.Apps ?? []).Select(a => GateRules.NormalizeAppHost(a.Host)).OfType<string>().Distinct())
                {
                    if (await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Host == host && a.PathPrefix == null, cancellationToken) is { } imported)
                    {
                        found.Add(Read("app:" + imported.Id, "Gated app", imported.Host, GateApiEndpoints.View(imported, names.Gate), GateLabels, names));
                    }
                }

                if (file?.LanNetworks is not null)
                {
                    var gate = await new SettingsStore(db, call.Time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
                    found.Add(new("gate-lan", "Gate", "settings", [("LAN networks", gate.LanNetworks.Count == 0 ? None : string.Join(", ", gate.LanNetworks))]));
                }

                return found;
        }
    }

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
                var fields = now.Fields.Select(f => new FieldChange(f.Label, was.Fields.FirstOrDefault(w => w.Label == f.Label).Value, f.Value))
                    .Where(f => f.Before != f.After)
                    .ToList();
                if (fields.Count > 0)
                {
                    changes.Add(new(was.Kind, was.Name, "change", fields));
                }
            }
        }

        return changes;
    }

    /// <summary>Group and category names, and what a gated app's view needs, for values in words.</summary>
    private sealed record Names(Dictionary<int, string> Groups, Dictionary<int, string> Categories, GateApiEndpoints.ViewContext Gate);

    private static async Task<Names> NamesAsync(AdminCall call, CancellationToken cancellationToken) => new(
        await call.Db.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, cancellationToken),
        await call.Db.Categories.AsNoTracking().ToDictionaryAsync(c => c.CategoryId, c => c.Name, cancellationToken),
        await GateApiEndpoints.ContextAsync(call, cancellationToken));

    private static Snapshot Read<T>(string key, string kind, string name, T view, Dictionary<string, string> labels, Names names)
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

        return new(key, kind, name, fields);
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
            ("Gated app", "allowGroups", JsonValueKind.Array) => value.GetArrayLength() == 0 ? None : string.Join(", ", value.EnumerateArray().Select(Group)),
            ("Tab", "categoryId", JsonValueKind.Number) => value.GetInt32() == 0
                ? CategoryRules.UnsortedName
                : names.Categories.GetValueOrDefault(value.GetInt32(), "category " + value.GetRawText()),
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
                JsonValueKind.String => item.GetString()!,
                JsonValueKind.Object => string.Join(" ", item.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Value.ToString())),
                _ => item.GetRawText(),
            })),
            _ => value.GetRawText(),
        };
    }
}
