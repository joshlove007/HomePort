using System.Security.Claims;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// A widget (installed or not) as the admin pages show it: its item, if it has one yet, its refresh setting, and its
/// settings page and icon from the page's [AdminNav] registration. Its status is Off (switched off), Needs setup (on but
/// missing a setting), Problem (on, and its latest load since HomePort started failed) or OK.
/// </summary>
internal sealed record WidgetRow(string Type, string Title, HomepageWidgetInfo? Widget, HomepageItem? Item, int? RefreshSeconds, AdminStatus Status)
{
    /// <summary>
    /// The widgets this row stands for when one settings page edits them together (<see cref="AdminNavAttribute.GroupsWidgets"/>):
    /// Custom HTML's blocks are one row, switched on and placed together.
    /// </summary>
    public IReadOnlyList<WidgetRow>? Parts { get; init; }

    public bool Enabled => Parts?.Any(part => part.Enabled) ?? Item?.Enabled ?? false;

    public int GroupId => Item?.RequiredGroupId ?? Widget?.Attribute.DefaultGroupId ?? GroupLevels.User;

    public int Order => Item?.Order ?? Widget?.Attribute.Order ?? int.MaxValue;

    public string? SettingsPage => Widget?.Attribute.SettingsPage;
}

/// <summary>Reads and changes the homepage widgets for the Homepage page and the widgets' own settings pages.</summary>
internal static class HomepageWidgetRows
{
    /// <summary>
    /// Every installed widget (or those <paramref name="include"/> picks), plus items whose widget isn't in this
    /// version, in homepage order. <paramref name="caller"/> is who asks: widgets' setup checks may look at them, as they
    /// look at the visitor on the homepage.
    /// </summary>
    public static async Task<List<WidgetRow>> LoadAsync(
        IServiceProvider services, HomepageWidgets widgets, ClaimsPrincipal caller, Func<HomepageWidgetInfo, bool>? include = null)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var settings = new SettingsStore(db, time);
        var items = await db.HomepageItems.AsNoTracking().OrderBy(i => i.Order).ThenBy(i => i.Id).ToListAsync();
        var rows = new List<WidgetRow>();
        foreach (var widget in widgets.All.Where(widget => include?.Invoke(widget) ?? true))
        {
            var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(widget.SettingsSection);
            var refreshMs = HomepageCards.ConfiguredMs(section.GetValueOrDefault(widget.Attribute.RefreshSetting));
            var item = items.FirstOrDefault(i => i.Type == widget.Type);
            var status = item is { Enabled: true } ? await StatusAsync(services, widget, item, caller) : AdminStatus.Off;
            rows.Add(new WidgetRow(widget.Type, widget.Title, widget, item, refreshMs / 1000, status));
        }

        if (include is null)
        {
            // Items whose widget isn't in this version (imported ones, for example) keep their place in the order.
            foreach (var item in items.Where(i => widgets.Find(i.Type)?.Type != i.Type).DistinctBy(i => i.Type))
            {
                rows.Add(new WidgetRow(item.Type, item.Type, null, item, null, AdminStatus.Off));
            }
        }

        return [.. rows.OrderBy(r => r.Order).ThenBy(r => r.Item?.Id ?? int.MaxValue)];
    }

    /// <summary>
    /// OK, unless the widget's own check (the same one the homepage uses) says a setting is missing, or its latest load
    /// failed (<see cref="WidgetHealth"/>).
    /// </summary>
    private static async Task<AdminStatus> StatusAsync(IServiceProvider services, HomepageWidgetInfo widget, HomepageItem item, ClaimsPrincipal caller)
    {
        // A stand-in request: the live connection has none, but the checks read the services and the caller from one.
        var http = new DefaultHttpContext { RequestServices = services, User = caller };
        try
        {
            var context = new HomepageWidgetContext(http, item, widget.SettingsSection, CurrentUser.From(caller).GroupId);
            if (await widget.Create().MissingSettingAsync(context) is not null)
            {
                return AdminStatus.NeedsSetup;
            }

            return services.GetService<WidgetHealth>()?.Snapshot().GetValueOrDefault(widget.Type) is { Failing: true } ? AdminStatus.Problem : AdminStatus.Ok;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A broken check shouldn't break the admin page; the homepage reports the widget's own error.
            return AdminStatus.Ok;
        }
    }

    /// <summary>
    /// <paramref name="rows"/> with the widgets of a page that edits several together (<see cref="AdminNavAttribute.GroupsWidgets"/>)
    /// as one row, named after the page, where the first of them that's on is (or the first of them, when none is).
    /// It's on when any of them is, and its status is the worst of theirs that are on.
    /// </summary>
    public static List<WidgetRow> Bundle(IReadOnlyList<WidgetRow> rows, IReadOnlyList<AdminNavItem> pages)
    {
        var result = new List<WidgetRow>();
        foreach (var row in rows)
        {
            var page = pages.FirstOrDefault(page => page.GroupsWidgets && WidgetSettingsLinks.SamePath(page.Href, row.SettingsPage));
            if (page is null)
            {
                result.Add(row);
                continue;
            }

            var parts = rows.Where(other => WidgetSettingsLinks.SamePath(page.Href, other.SettingsPage)).ToList();
            if (ReferenceEquals(row, parts.FirstOrDefault(part => part.Enabled) ?? parts[0]))
            {
                var on = parts.Where(part => part.Enabled).ToList();
                var status = on.Count == 0 ? AdminStatus.Off
                    : on.Any(part => part.Status == AdminStatus.Problem) ? AdminStatus.Problem
                    : on.Any(part => part.Status == AdminStatus.NeedsSetup) ? AdminStatus.NeedsSetup
                    : AdminStatus.Ok;
                result.Add(new WidgetRow(page.Href, page.Title, row.Widget, null, null, status) { Parts = parts });
            }
        }

        return result;
    }

    /// <summary>The "who sees it" choices: each group "and above", then anyone signed in and everyone.</summary>
    public static async Task<List<(int Id, string Name)>> GroupChoicesAsync(HomePortDb db)
    {
        var groups = await db.Groups.AsNoTracking().Where(g => g.Id != GroupLevels.Guest).OrderBy(g => g.Id).ToListAsync();
        return
        [
            .. groups.Select(group => (group.Id, group.Id == GroupLevels.Admin ? group.Name : $"{group.Name} and above")),
            (GroupLevels.AnySignedIn, "Anyone signed in"),
            (GroupLevels.Guest, "Everyone, also guests"),
        ];
    }

    public static Func<HomePortDb, CurrentUser, Task<AdminError?>> SaveItem(WidgetRow row, bool enabled, int groupId, TimeProvider time) =>
        async (db, caller) =>
        {
            if (await HomepageRules.SaveItemAsync(db, row.Widget!, enabled, groupId, CancellationToken.None) is { } error)
            {
                return error;
            }

            AdminAudit.Add(db, caller, time, "homepage.update", $"Homepage widget '{row.Type}': enabled {enabled}, group {groupId}");
            await db.SaveChangesAsync();
            return null;
        };

    public static Func<HomePortDb, CurrentUser, Task<AdminError?>> SetRefresh(WidgetRow row, int? seconds, TimeProvider time) =>
        async (db, caller) =>
        {
            if (await HomepageRules.SetRefreshAsync(new SettingsStore(db, time), row.Widget!, seconds, CancellationToken.None) is { } error)
            {
                return error;
            }

            AdminAudit.Add(db, caller, time, "homepage.update", $"Homepage widget '{row.Type}': refresh");
            await db.SaveChangesAsync();
            return null;
        };
}
