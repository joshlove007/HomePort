using System.Globalization;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <summary>A card to render and the widget that renders it.</summary>
internal sealed record HomepageCardView(HomepageCard Card, HomepageWidgetInfo Widget);

/// <summary>Which cards the caller sees, in which order, refreshing how often.</summary>
internal static class HomepageCards
{
    /// <summary>Shortest refresh interval a setting can ask for, so a typo can't hammer an app.</summary>
    public const int MinRefreshMs = 5_000;

    /// <summary>The caller's cards: enabled, allowed for their group, set up, in the configured order.</summary>
    public static async Task<IReadOnlyList<HomepageCardView>> ForCallerAsync(HttpContext http)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var settings = http.RequestServices.GetRequiredService<SettingsStore>();
        var widgets = http.RequestServices.GetRequiredService<HomepageWidgets>();
        var caller = CurrentUser.From(http);
        var items = await db.HomepageItems.AsNoTracking().ToListAsync(http.RequestAborted);

        var cards = new List<HomepageCardView>();
        foreach (var (item, widget) in Arrange(items, widgets, caller.GroupId))
        {
            var context = new HomepageWidgetContext(http, item, widget.SettingsSection, caller.GroupId);
            if (await widget.Create().MissingSettingAsync(context) is not null)
            {
                continue;
            }

            var refreshMs = await RefreshMsAsync(settings, widget, http.RequestAborted);
            cards.Add(new HomepageCardView(new HomepageCard(item.Id, widget.Type, widget.Title, widget.DataUrl, refreshMs), widget));
        }

        return cards;
    }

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
