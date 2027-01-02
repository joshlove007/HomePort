using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.AdminApi;

namespace HomePort.Web.Tabs;

/// <summary>What the Portal settings page and <c>PATCH /settings/portal</c> save: the menu, and which sites the portal may show in a frame.</summary>
internal static class PortalSettingsAdmin
{
    /// <summary>
    /// Saves <paramref name="edited"/>. Only the page's own settings change; the rest of the section (the mode, sandbox,
    /// iframe permissions, Organizr's other keys) is kept.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(AdminCall call, PortalSettings edited, CancellationToken cancellationToken)
    {
        var invalid = new List<string>();
        var extra = edited.ExtraFrameSources(invalid);
        if (edited.LimitsFrameSources && invalid.Count > 0)
        {
            return ApiBody.FieldError("frameSourcesList", "Each site is an origin such as https://app.example.com, without a path.");
        }

        var store = call.Services.GetRequiredService<SettingsStore>();
        var before = await store.GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken);
        if (before.Damaged && call.Caller.GroupId != GroupLevels.Admin)
        {
            return AdminWrite.Damaged;
        }

        // Of what can't be read, the fields that still can are kept. Half a character in a field that nothing here reads damages none of
        // these settings, but it can't be written again either.
        var broken = await store.ReadAsync(PortalSettings.Section, cancellationToken) is { } row && SettingsJson.HasBrokenText(row.Json);
        var stored = before.Damaged || broken
            ? JsonSerializer.SerializeToNode(await store.GetToRepairAsync<PortalSettings>(PortalSettings.Section, cancellationToken), JsonSerializerOptions.Web)!.Deserialize<Dictionary<string, JsonNode?>>()!
            : await store.GetAsync<Dictionary<string, JsonNode?>>(PortalSettings.Section, cancellationToken);
        if (AllowsMoreFrames(before, edited) && await call.ConfirmAsync(ConfirmGroup.Apps, cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        stored["navigationStyle"] = PortalNavigation.Resolve(edited.NavigationStyle, null);
        stored["unsortedTabs"] = edited.UnsortedAtBottom ? "bottom" : "top";
        stored["expandCategoriesByDefault"] = edited.ExpandCategoriesByDefault;
        stored["autoCollapseCategories"] = edited.AutoCollapseCategories;
        stored["iconBackgrounds"] = edited.SubtleIconTiles ? "subtle" : "none";
        stored["sectionIcons"] = edited.SectionIcons;
        var frameSources = FrameSources(edited);
        stored["frameSources"] = frameSources;
        stored["frameSourcesList"] = string.Join('\n', extra);
        var changed = ChangedFields.Between(Menu(before), Menu(edited));
        if (FrameSources(before) != frameSources || !before.ExtraFrameSources().SequenceEqual(extra, StringComparer.OrdinalIgnoreCase))
        {
            changed.Add(FrameSourcesAudit(before, frameSources, extra));
        }

        AdminAudit.Add(call, "config.update", $"Portal menu: {ChangedFields.Words(changed)}");
        SettingsRepair.Audit(call.Db, call.Caller, call.Time, PortalSettings.Section, before);
        await store.SaveAsync(PortalSettings.Section, stored, cancellationToken);
        return null;
    }

    /// <summary>The menu's settings as they're saved.</summary>
    private static object Menu(PortalSettings settings) => new
    {
        NavigationStyle = PortalNavigation.Resolve(settings.NavigationStyle, null),
        UnsortedTabs = settings.UnsortedAtBottom ? "bottom" : "top",
        settings.ExpandCategoriesByDefault,
        settings.AutoCollapseCategories,
        IconBackgrounds = settings.SubtleIconTiles ? "subtle" : "none",
        settings.SectionIcons,
    };

    /// <summary>Whether a site is new on the list, or any site may be framed again: then a person confirms it's them.</summary>
    internal static bool AllowsMoreFrames(PortalSettings before, PortalSettings after) =>
        (before.LimitsFrameSources && !after.LimitsFrameSources) ||
        after.ExtraFrameSources().Except(before.ExtraFrameSources(), StringComparer.OrdinalIgnoreCase).Any();

    /// <summary><see cref="PortalSettings.FrameSources"/> as one of its two values.</summary>
    public static string FrameSources(PortalSettings settings) =>
        settings.LimitsFrameSources ? PortalSettings.TabFrameSources : PortalSettings.AnyFrameSources;

    /// <summary>The frame sources part of the audit entry: what the setting went from and to, and the list when it changed.</summary>
    internal static string FrameSourcesAudit(PortalSettings before, string frameSources, IReadOnlyList<string> extra)
    {
        var old = FrameSources(before);
        var listChanged = !before.ExtraFrameSources().SequenceEqual(extra, StringComparer.OrdinalIgnoreCase);
        return (old == frameSources ? "frameSources" : $"frameSources ({old} -> {frameSources})") +
            (listChanged ? $", frameSourcesList ({extra.Count} site(s))" : string.Empty);
    }
}
