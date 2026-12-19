using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.CustomHtml;

/// <summary>
/// What the custom HTML settings page does, testable without a browser. A block's HTML and whether its scripts may run
/// are an admin's alone (as <c>customHTML01</c>... are in the config API); co-admins may change its title and height.
/// Every save is audited with the names of what changed, never the HTML.
/// </summary>
internal static class CustomHtmlAdmin
{
    /// <summary>Saves block <paramref name="block"/>. A co-admin's HTML and script choice are ignored: the stored ones stay.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, TimeProvider time, CurrentUser caller, int block, CustomHtmlSettings submitted, CancellationToken cancellationToken)
    {
        if (block is < 1 or > CustomHtmlSettings.Blocks)
        {
            return AdminError.Invalid("Block");
        }

        var section = CustomHtmlSettings.SectionFor(block);
        var stored = await settings.GetAsync<CustomHtmlSettings>(section, cancellationToken);
        var next = Effective(submitted, stored, caller);
        if (Validate(next) is { } invalid)
        {
            return invalid;
        }

        var changed = Changes(stored, next);
        if (changed.Count == 0)
        {
            return null;
        }

        await settings.SaveAsync(section, next, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", $"Custom HTML {block}: {string.Join(", ", changed)}");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    internal static CustomHtmlSettings Effective(CustomHtmlSettings submitted, CustomHtmlSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return new CustomHtmlSettings
        {
            Html = admin ? submitted.Html ?? string.Empty : stored.Html,
            AllowScripts = admin ? submitted.AllowScripts : stored.AllowScripts,
            Title = submitted.Title?.Trim() ?? string.Empty,
            Height = submitted.Height,
        };
    }

    internal static AdminError? Validate(CustomHtmlSettings settings)
    {
        if (settings.Html.Length > CustomHtmlSettings.MaxHtmlLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the HTML to {CustomHtmlSettings.MaxHtmlLength:N0} characters.");
        }

        if (settings.Title.Length > CustomHtmlSettings.MaxTitleLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the title to {CustomHtmlSettings.MaxTitleLength} characters.");
        }

        return settings.Height is < CustomHtmlSettings.MinHeight or > CustomHtmlSettings.MaxHeight
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"Make the height {CustomHtmlSettings.MinHeight} to {CustomHtmlSettings.MaxHeight} pixels.")
            : null;
    }

    private static List<string> Changes(CustomHtmlSettings before, CustomHtmlSettings after)
    {
        var changed = new List<string>();
        if (before.Html != after.Html)
        {
            changed.Add("html");
        }

        if (before.AllowScripts != after.AllowScripts)
        {
            changed.Add(after.AllowScripts ? "scripts allowed" : "scripts blocked");
        }

        if (before.Title != after.Title)
        {
            changed.Add("title");
        }

        if (before.Height != after.Height)
        {
            changed.Add("height");
        }

        return changed;
    }

    /// <summary>
    /// Every block as the settings page lists them, in homepage order (blocks without an item last, by number): its
    /// settings, and its homepage item's switch and group.
    /// </summary>
    public static async Task<List<CustomHtmlBlock>> LoadBlocksAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        var items = await db.HomepageItems.AsNoTracking().OrderBy(i => i.Order).ThenBy(i => i.Id).ToListAsync(cancellationToken);
        var blocks = new List<(CustomHtmlBlock Block, int Order)>();
        for (var block = 1; block <= CustomHtmlSettings.Blocks; block++)
        {
            var type = CustomHtmlSettings.TypeFor(block);
            var item = items.FirstOrDefault(i => i.Type == type);
            var stored = await settings.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(block), cancellationToken);
            blocks.Add((new CustomHtmlBlock
            {
                Block = block,
                Enabled = item?.Enabled ?? false,
                GroupId = item?.RequiredGroupId ?? GroupLevels.User,
                Settings = stored,
                Listed = item is { Enabled: true } || !string.IsNullOrWhiteSpace(stored.Html) || !string.IsNullOrWhiteSpace(stored.Title),
            }, item is null ? int.MaxValue : items.IndexOf(item)));
        }

        return [.. blocks.OrderBy(b => b.Order).ThenBy(b => b.Block.Block).Select(b => b.Block)];
    }

    /// <summary>
    /// Saves the page: each block's settings (<see cref="SaveAsync"/>, so a co-admin's HTML is ignored) and its switch
    /// and group. A block taken off the list is emptied and switched off. A block switched on joins the others on the
    /// homepage, right after the last one that's on, since the Homepage page lists them as one row. One transaction:
    /// the caller runs it in <c>AdminWrite</c>, so the first error leaves everything as it was.
    /// </summary>
    public static async Task<AdminError?> SaveBlocksAsync(
        HomePortDb db, SettingsStore settings, HomepageWidgets widgets, TimeProvider time, CurrentUser caller, IReadOnlyList<CustomHtmlBlock> blocks,
        CancellationToken cancellationToken)
    {
        var switchedOn = new List<string>();
        var on = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks)
        {
            if (block.Block is < 1 or > CustomHtmlSettings.Blocks || widgets.Find(block.Type) is not { } widget)
            {
                return AdminError.Invalid("Block");
            }

            if (await SaveAsync(db, settings, time, caller, block.Block, block.Listed ? block.Settings : new CustomHtmlSettings(), cancellationToken) is { } error)
            {
                return error;
            }

            var enabled = block.Listed && block.Enabled;
            if (enabled)
            {
                on.Add(block.Type);
            }

            var item = await db.HomepageItems.AsNoTracking().Where(i => i.Type == block.Type).OrderBy(i => i.Order).ThenBy(i => i.Id).FirstOrDefaultAsync(cancellationToken);
            if (item is null ? !enabled : item.Enabled == enabled && item.RequiredGroupId == block.GroupId)
            {
                continue;
            }

            if (await HomepageRules.SaveItemAsync(db, widget, enabled, block.GroupId, cancellationToken) is { } invalid)
            {
                return invalid;
            }

            AdminAudit.Add(db, caller, time, "homepage.update", $"Homepage widget '{block.Type}': enabled {enabled}, group {block.GroupId}");
            await db.SaveChangesAsync(cancellationToken);
            if (enabled && item is not { Enabled: true })
            {
                switchedOn.Add(block.Type);
            }
        }

        if (switchedOn.Count > 0)
        {
            var order = await db.HomepageItems.OrderBy(i => i.Order).ThenBy(i => i.Id).Select(i => i.Type).ToListAsync(cancellationToken);
            foreach (var type in switchedOn)
            {
                var at = order.IndexOf(type);
                var anchor = order.FindLastIndex(other => other != type && on.Contains(other));
                if (at < 0 || anchor < 0)
                {
                    continue;
                }

                order.RemoveAt(at);
                order.Insert(anchor > at ? anchor : anchor + 1, type);
            }

            await HomepageRules.ReorderAsync(db, widgets, order, cancellationToken);
        }

        return null;
    }
}

/// <summary>One custom HTML block as its settings page edits it.</summary>
public sealed class CustomHtmlBlock
{
    public int Block { get; set; }

    /// <summary>Its homepage item's switch.</summary>
    public bool Enabled { get; set; }

    /// <summary>Who sees it: a group id, 998 anyone signed in, 999 everyone.</summary>
    public int GroupId { get; set; } = GroupLevels.User;

    /// <summary>On the page's list: switched on, or with HTML or a title. Add block lists the next free one.</summary>
    public bool Listed { get; set; }

    public CustomHtmlSettings Settings { get; set; } = new();

    [JsonIgnore]
    public string Type => CustomHtmlSettings.TypeFor(Block);

    /// <summary>What its card is called on the homepage.</summary>
    [JsonIgnore]
    public string Name => string.IsNullOrWhiteSpace(Settings.Title) ? $"Custom HTML {Block}" : Settings.Title.Trim();
}
