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
            RefreshMs = submitted.RefreshMs,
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

        if (settings.Height is < CustomHtmlSettings.MinHeight or > CustomHtmlSettings.MaxHeight)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Make the height {CustomHtmlSettings.MinHeight} to {CustomHtmlSettings.MaxHeight} pixels.");
        }

        return settings.RefreshMs is < 0 or > HomepageRules.MaxRefreshSeconds * 1000 || settings.RefreshMs is > 0 and < HomepageCards.MinRefreshMs
            ? new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.")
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

        if (before.RefreshMs != after.RefreshMs)
        {
            changed.Add("refresh");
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
    /// Saves the page: only the blocks the admin changed since the page loaded (<paramref name="loaded"/>), and of those
    /// only what changed, each on top of what's stored now, so a block or a field someone else changed meanwhile (another
    /// tab, the config API, the importer) keeps their change. Settings go through <see cref="SaveAsync"/> (a co-admin's
    /// HTML is ignored); the switch and group through the block's homepage item. A block taken off the list is emptied
    /// and switched off. A block switched on joins the others on the homepage, right after the last one that's on, since
    /// the Homepage page lists them as one row. One transaction: the caller runs it in <c>AdminWrite</c>, so the first
    /// error leaves everything as it was.
    /// </summary>
    public static async Task<AdminError?> SaveBlocksAsync(
        HomePortDb db, SettingsStore settings, HomepageWidgets widgets, TimeProvider time, CurrentUser caller,
        IReadOnlyList<CustomHtmlBlock> loaded, IReadOnlyList<CustomHtmlBlock> edited, CancellationToken cancellationToken)
    {
        var switchedOn = new List<string>();
        foreach (var block in edited)
        {
            if (block.Block is < 1 or > CustomHtmlSettings.Blocks || widgets.Find(block.Type) is not { } widget)
            {
                return AdminError.Invalid("Block");
            }

            var before = loaded.FirstOrDefault(b => b.Block == block.Block) ?? new CustomHtmlBlock { Block = block.Block };
            // The loaded values are what's compared, also for a block that wasn't listed (it can hold scripts allowed
            // or a height from before it was removed, or from an import); only a removed block's new state is empty.
            var (was, now) = (before.Settings, block.Listed ? block.Settings : new CustomHtmlSettings());
            if ((before.Listed || block.Listed) && Changed(was, now))
            {
                var stored = await settings.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(block.Block), cancellationToken);
                var next = new CustomHtmlSettings
                {
                    Html = now.Html != was.Html ? now.Html : stored.Html,
                    AllowScripts = now.AllowScripts != was.AllowScripts ? now.AllowScripts : stored.AllowScripts,
                    Title = now.Title != was.Title ? now.Title : stored.Title,
                    Height = now.Height != was.Height ? now.Height : stored.Height,
                    RefreshMs = now.RefreshMs != was.RefreshMs ? now.RefreshMs : stored.RefreshMs,
                };
                if (await SaveAsync(db, settings, time, caller, block.Block, next, cancellationToken) is { } error)
                {
                    return error;
                }
            }

            var (wasOn, isOn) = (before.Listed && before.Enabled, block.Listed && block.Enabled);
            if (wasOn == isOn && before.GroupId == block.GroupId)
            {
                continue;
            }

            var item = await db.HomepageItems.AsNoTracking().Where(i => i.Type == block.Type).OrderBy(i => i.Order).ThenBy(i => i.Id).FirstOrDefaultAsync(cancellationToken);
            var enabled = wasOn != isOn ? isOn : item?.Enabled ?? false;
            var groupId = before.GroupId != block.GroupId ? block.GroupId : item?.RequiredGroupId ?? GroupLevels.User;
            // No item yet: one is only needed for a block that's on or isn't for the default group.
            if (item is null ? !enabled && groupId == GroupLevels.User : item.Enabled == enabled && item.RequiredGroupId == groupId)
            {
                continue;
            }

            if (await HomepageRules.SaveItemAsync(db, widget, enabled, groupId, cancellationToken) is { } invalid)
            {
                return invalid;
            }

            AdminAudit.Add(db, caller, time, "homepage.update", $"Homepage widget '{block.Type}': enabled {enabled}, group {groupId}");
            await db.SaveChangesAsync(cancellationToken);
            if (enabled && item is not { Enabled: true })
            {
                switchedOn.Add(block.Type);
            }
        }

        if (switchedOn.Count > 0)
        {
            var items = await db.HomepageItems.OrderBy(i => i.Order).ThenBy(i => i.Id).Select(i => new { i.Type, i.Enabled }).ToListAsync(cancellationToken);
            var on = items.Where(i => i.Enabled && CustomHtmlSettings.BlockOf(i.Type) is not null).Select(i => i.Type).ToHashSet(StringComparer.Ordinal);
            var order = items.Select(i => i.Type).ToList();
            // Each one goes after the last block that's on, leaving out those of this save not placed yet: two blocks
            // switched on together line up behind the ones already shown, not behind each other where they were.
            var unplaced = switchedOn.ToHashSet(StringComparer.Ordinal);
            foreach (var type in switchedOn)
            {
                unplaced.Remove(type);
                var at = order.IndexOf(type);
                var anchor = order.FindLastIndex(other => other != type && on.Contains(other) && !unplaced.Contains(other));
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


    private static bool Changed(CustomHtmlSettings a, CustomHtmlSettings b) =>
        a.Html != b.Html || a.AllowScripts != b.AllowScripts || a.Title != b.Title || a.Height != b.Height || a.RefreshMs != b.RefreshMs;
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
