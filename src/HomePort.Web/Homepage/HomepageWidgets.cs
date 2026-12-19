using System.Reflection;
using System.Text.RegularExpressions;
using HomePort.Web.Tabs;

namespace HomePort.Web.Homepage;

/// <summary>A discovered widget: its <see cref="HomepageWidgetAttribute"/> and component type.</summary>
internal sealed record HomepageWidgetInfo(HomepageWidgetAttribute Attribute, Type Component)
{
    public string Type => Attribute.Type;

    public string Title => Attribute.Title;

    public string SettingsSection => Attribute.SettingsSection ?? $"homepage.{Type}";

    public string EnabledKey => Attribute.EnabledKey ?? $"homepage{char.ToUpperInvariant(Type[0])}{Type[1..]}Enabled";

    /// <summary>Where homepage.js fetches the card's data.</summary>
    public string DataUrl => HomepageEndpoints.DataPath + Type;

    /// <summary>The widget's admin page, or the homepage admin page when it has none of its own.</summary>
    public string SettingsLink => Attribute.SettingsPage ?? HomepageCards.AdminPage;

    /// <summary>The app logo for the card's header.</summary>
    public TabIcon Icon => TabIcons.Resolve(Attribute.Icon ?? DefaultIcon(Type));

    // dashboard-icons names where they differ from the widget type; queue widgets share their app's logo.
    private static string DefaultIcon(string type)
    {
        var app = type.EndsWith("queue", StringComparison.Ordinal) && type.Length > "queue".Length ? type[..^"queue".Length] : type;
        return app switch
        {
            "pihole" => "dashboard-icons::pi-hole",
            "adguard" => "dashboard-icons::adguard-home",
            "uptimekuma" => "dashboard-icons::uptime-kuma",
            "speedtest" => "dashboard-icons::librespeed",
            "bookmarks" => "materialize::bookmark-multiple",
            _ => "dashboard-icons::" + app,
        };
    }

    /// <summary>A fresh instance for calling the widget's hooks.</summary>
    public HomepageWidgetComponent Create() => (HomepageWidgetComponent)Activator.CreateInstance(Component)!;
}

/// <summary>Every homepage widget, found by looking for <see cref="HomepageWidgetAttribute"/>. Registered as a singleton.</summary>
internal sealed partial class HomepageWidgets
{
    private HomepageWidgets(IReadOnlyList<HomepageWidgetInfo> all) => All = all;

    /// <summary>In their default order, then by title.</summary>
    public IReadOnlyList<HomepageWidgetInfo> All { get; }

    /// <summary>The widget with this type, or null.</summary>
    public HomepageWidgetInfo? Find(string? type) =>
        All.FirstOrDefault(widget => string.Equals(widget.Type, type, StringComparison.OrdinalIgnoreCase));

    /// <summary>The widgets in HomePort.Web.</summary>
    public static HomepageWidgets Discover() => Discover(typeof(HomepageWidgets).Assembly.GetTypes());

    /// <summary>The widgets among <paramref name="types"/>. Throws at startup for a bad or duplicate type id.</summary>
    public static HomepageWidgets Discover(IEnumerable<Type> types)
    {
        var widgets = types
            .Where(type => !type.IsAbstract && typeof(HomepageWidgetComponent).IsAssignableFrom(type))
            .Select(type => (Type: type, Attribute: type.GetCustomAttribute<HomepageWidgetAttribute>()))
            .Where(found => found.Attribute is not null)
            .Select(found => new HomepageWidgetInfo(found.Attribute!, found.Type))
            .OrderBy(widget => widget.Attribute.Order)
            .ThenBy(widget => widget.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var widget in widgets)
        {
            if (!TypePattern().IsMatch(widget.Type))
            {
                throw new InvalidOperationException($"Homepage widget {widget.Component.Name}: type '{widget.Type}' must be lower-case letters, digits and dashes (at most 50).");
            }

            if (widget.Component.GetConstructor(Type.EmptyTypes) is null)
            {
                throw new InvalidOperationException($"Homepage widget {widget.Component.Name} needs a parameterless constructor.");
            }
        }

        if (widgets.GroupBy(widget => widget.Type).FirstOrDefault(group => group.Count() > 1) is { } duplicate)
        {
            throw new InvalidOperationException($"More than one homepage widget uses the type '{duplicate.Key}': {string.Join(", ", duplicate.Select(w => w.Component.Name))}.");
        }

        return new HomepageWidgets(widgets);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,49}$")]
    private static partial Regex TypePattern();
}
