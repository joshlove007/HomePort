using System.Globalization;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <summary>A card to render and the widget that renders it. <see cref="Ghost"/> is set for a card only admins see.</summary>
internal sealed record HomepageCardView(HomepageCard Card, HomepageWidgetInfo Widget, HomepageGhost? Ghost = null);

/// <summary>Why a switched-on widget can't show (for Co-Admins and up), and the label of the link that fixes it.</summary>
internal sealed record HomepageGhost(string Reason, string Action);

/// <summary>Which cards the caller sees, in which order, refreshing how often.</summary>
internal static class HomepageCards
{
    /// <summary>Shortest refresh interval a setting can ask for, so a typo can't hammer an app.</summary>
    public const int MinRefreshMs = 5_000;

    /// <summary>The homepage admin page, for widgets without a settings page of their own.</summary>
    public const string AdminPage = "/admin/homepage";

    /// <summary>
    /// The caller's cards: enabled, allowed for their group, set up, in the configured order. Co-Admins and up also get
    /// a ghost card for each widget that's switched on but not set up (or whose plugin is off), saying why.
    /// </summary>
    public static async Task<IReadOnlyList<HomepageCardView>> ForCallerAsync(HttpContext http)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var settings = http.RequestServices.GetRequiredService<SettingsStore>();
        var widgets = http.RequestServices.GetRequiredService<HomepageWidgets>();
        var caller = CurrentUser.From(http);
        var canFix = caller.Meets(GroupLevels.CoAdmin);
        var items = await db.HomepageItems.AsNoTracking().ToListAsync(http.RequestAborted);

        var cards = new List<HomepageCardView>();
        foreach (var (item, widget) in Arrange(items, widgets, caller.GroupId))
        {
            var context = new HomepageWidgetContext(http, item, widget.SettingsSection, caller.GroupId);
            if (await widget.Create().MissingSettingAsync(context) is { } missing)
            {
                if (canFix)
                {
                    cards.Add(new HomepageCardView(new HomepageCard(item.Id, widget.Type, widget.Title, widget.DataUrl, 0), widget, Ghost(widget, missing)));
                }

                continue;
            }

            var refreshMs = await RefreshMsAsync(settings, widget, http.RequestAborted);
            cards.Add(new HomepageCardView(new HomepageCard(item.Id, widget.Type, widget.Title, widget.DataUrl, refreshMs), widget));
        }

        return cards;
    }

    /// <summary>Plugins name their switch as the missing setting (Organizr's <c>BOOKMARK-enabled</c>); anything else needs setting up.</summary>
    internal static HomepageGhost Ghost(HomepageWidgetInfo widget, string missing) =>
        missing.EndsWith("-enabled", StringComparison.OrdinalIgnoreCase)
            ? new HomepageGhost($"The {widget.Title} plugin is switched off, so this widget has nothing to show.", "Turn on the plugin")
            : new HomepageGhost($"{widget.Title} isn't set up yet, so this widget can't show anything.", "Set it up");

    /// <summary>
    /// Each installed widget's item (its first row by order, then id, as the gate picks it), kept when it's enabled and
    /// the caller meets its group, in ascending order; equal orders keep the older item first.
    /// </summary>
    internal static IEnumerable<(HomepageItem Item, HomepageWidgetInfo Widget)> Arrange(IEnumerable<HomepageItem> items, HomepageWidgets widgets, int callerGroupId) =>
        items
            .GroupBy(item => item.Type, StringComparer.Ordinal)
            .Select(group => group.OrderBy(item => item.Order).ThenBy(item => item.Id).First())
            .Where(item => HomepageGate.Check(item, string.Empty, callerGroupId) is null)
            .Select(item => (Item: item, Widget: widgets.Find(item.Type)))
            .Where(found => found.Widget is not null && found.Widget.Type == found.Item.Type)
            .OrderBy(found => found.Item.Order)
            .ThenBy(found => found.Item.Id)
            .Select(found => (found.Item, found.Widget!));

    /// <summary>The widget's refresh interval in ms, from its settings section or its default.</summary>
    public static async Task<int> RefreshMsAsync(SettingsStore settings, HomepageWidgetInfo widget, CancellationToken cancellationToken)
    {
        var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(widget.SettingsSection, cancellationToken);
        return RefreshMs(section.GetValueOrDefault(widget.Attribute.RefreshSetting), widget.Attribute.RefreshSeconds);
    }

    /// <summary>0 means load once. Below <see cref="MinRefreshMs"/> counts as that minimum.</summary>
    internal static int RefreshMs(JsonNode? value, int defaultSeconds)
    {
        var result = ConfiguredMs(value) ?? defaultSeconds * 1000;
        return result <= 0 ? 0 : Math.Max(result, MinRefreshMs);
    }

    /// <summary>A refresh setting's value: a number or a numeric string (as Organizr stores them), else null.</summary>
    internal static int? ConfiguredMs(JsonNode? value) =>
        value is not JsonValue json ? null
        : json.TryGetValue<int>(out var number) ? number
        : json.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;
}
