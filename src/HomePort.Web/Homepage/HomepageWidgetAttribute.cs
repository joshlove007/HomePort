namespace HomePort.Web.Homepage;

/// <summary>
/// Makes a component a homepage widget: <c>@attribute [HomepageWidget("plex", "Plex", Order = 30)]</c> on
/// <c>Homepage/Widgets/&lt;Name&gt;/&lt;Name&gt;Widget.razor</c>, which inherits <see cref="HomepageWidgetComponent"/>.
/// Widgets are found at startup; adding one never means editing a shared file. See docs/development.md.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
internal sealed class HomepageWidgetAttribute(string type, string title) : Attribute
{
    /// <summary>The widget's id: lower-case letters, digits and dashes. It's <c>HomepageItem.Type</c> and part of its routes.</summary>
    public string Type { get; } = type;

    /// <summary>Shown to admins, and to screen readers as the card's label.</summary>
    public string Title { get; } = title;

    /// <summary>A sentence for the admin page.</summary>
    public string? Description { get; set; }

    /// <summary>Position given to the widget until an admin orders the homepage (lower is higher).</summary>
    public int Order { get; set; } = 100;

    /// <summary>Who sees the card until an admin picks a group (<c>HomepageItem.RequiredGroupId</c> of a new item).</summary>
    public int DefaultGroupId { get; set; } = OwnWaters.Identity.GroupLevels.User;

    /// <summary>How often the card reloads its data unless the settings say otherwise; 0 loads it once.</summary>
    public int RefreshSeconds { get; set; } = 60;

    /// <summary>The widget's settings section in <c>SettingsStore</c>; <c>homepage.&lt;type&gt;</c> when not set.</summary>
    public string? SettingsSection { get; set; }

    /// <summary>
    /// Other sections the widget's address, key or feeds come from (Jellyfin's are in <c>sso.jellyfin</c>). When one of them
    /// changes, what the app answered before says nothing about the widget any more (<see cref="WidgetPrints"/>).
    /// </summary>
    public string[] AlsoReads { get; set; } = [];

    /// <summary>The property in that section holding the refresh interval in milliseconds, as the importer stores it.</summary>
    public string RefreshSetting { get; set; } = "refreshMs";

    /// <summary>
    /// The Organizr config key named when the item is off (<c>"&lt;key&gt; module is not enabled"</c>), for example
    /// <c>homepagePlexEnabled</c>. Defaults to <c>homepage&lt;Type&gt;Enabled</c>.
    /// </summary>
    public string? EnabledKey { get; set; }

    /// <summary>The widget's own admin page, linked from the homepage admin page, for example <c>/admin/homepage/plex</c>.</summary>
    public string? SettingsPage { get; set; }

    /// <summary>An extra script under wwwroot for richer rendering, for example <c>js/widgets/plex.js</c>. Most widgets don't need one.</summary>
    public string? Script { get; set; }

    /// <summary>
    /// The app logo in the card's header, as an icon reference (<c>dashboard-icons::sonarr</c>, <c>materialize::bookmark</c>).
    /// When not set, the dashboard-icons logo named after the type (without a <c>queue</c> suffix) is used.
    /// </summary>
    public string? Icon { get; set; }

    /// <summary>
    /// Rendered at the top of the homepage as its page header, without the card chrome and without loading data
    /// (the Welcome greeting). Its item still decides whether, and for whom, it's shown.
    /// </summary>
    public bool PageHeader { get; set; }
}
