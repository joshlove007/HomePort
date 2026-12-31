using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>How a tab opens. The numbers match Organizr's <c>type</c> column.</summary>
public enum TabType
{
    /// <summary>A HomePort page (homepage, settings, bookmarks) shown in the portal.</summary>
    Internal = 0,
    Iframe = 1,
    NewWindow = 2,
}

/// <summary>What happens after <see cref="Tab.TimeoutMs"/> of inactivity. The numbers match Organizr's <c>timeout</c> column.</summary>
public enum TabTimeout
{
    None = 0,
    Close = 1,
    Reload = 2,
}

/// <summary>
/// What an iframe tab may do inside HomePort: its <c>sandbox</c>, <c>allow</c> and <c>referrerpolicy</c>. HomePort's
/// own, not an Organizr column. The presets are in <c>HomePort.Web.Tabs.FramePolicy</c>.
/// </summary>
public enum IframeSecurity
{
    /// <summary>The portal-wide <c>portal.sandbox</c> and <c>portal.iframeAllow</c> settings, minus camera, microphone and screen capture.</summary>
    Compatible = 0,

    /// <summary>Everything apps were seen to need, without letting the app replace HomePort unless clicked.</summary>
    Recommended = 1,

    /// <summary>Scripts, forms and its own storage only.</summary>
    Strict = 2,

    /// <summary><see cref="Tab.IframeSandbox"/>, <see cref="Tab.IframeAllow"/> and <see cref="Tab.IframeReferrerPolicy"/>.</summary>
    Custom = 3,
}

/// <summary>A menu entry. Visibility rule and field meanings: docs/spec/api/tabs.md.</summary>
public sealed class Tab
{
    public int Id { get; set; }

    /// <summary>Unique (case-insensitive), at most 50 characters.</summary>
    [MaxLength(50)]
    public required string Name { get; set; }

    [MaxLength(2000)]
    public string? Url { get; set; }

    /// <summary>Used instead of <see cref="Url"/> for clients on the local network.</summary>
    [MaxLength(2000)]
    public string? LocalUrl { get; set; }

    /// <summary>Refers to <see cref="Category.CategoryId"/>, not the category's row id. Not a foreign key: orphans show as Unsorted.</summary>
    public int CategoryId { get; set; }

    public TabType Type { get; set; } = TabType.Iframe;

    /// <summary>
    /// Only for <see cref="TabType.NewWindow"/>: open the app in the portal's own window instead of a new
    /// one (the gate can add the HomePort bar to it). Organizr-compatible routes keep reporting type 2.
    /// </summary>
    public bool SameWindow { get; set; }

    /// <summary>Least privileged group that sees the tab (callers with group id &lt;= this).</summary>
    public int GroupId { get; set; } = GroupLevels.User;

    /// <summary>Most privileged group that sees the tab (callers with group id &gt;= this).</summary>
    public int GroupIdMax { get; set; }

    /// <summary>Also show the tab to admins and co-admins outside the group range.</summary>
    public bool AddToAdmin { get; set; }

    public bool Enabled { get; set; }

    /// <summary>The tab opened at start-up. Only one tab has it.</summary>
    public bool IsDefault { get; set; }

    public int Order { get; set; }

    [MaxLength(1000)]
    public string? Image { get; set; }

    /// <summary>
    /// Organizr's "show on the splash page" flag. Kept for the compat routes and the importer; HomePort's app launcher
    /// shows every tab, so nothing in the portal reads it and the tab editor doesn't offer it.
    /// </summary>
    public bool Splash { get; set; }

    /// <summary>Show an up/down dot in the menu, from the gate's own check of the app. A tab the gate doesn't check shows none.</summary>
    public bool Ping { get; set; }

    /// <summary>Organizr's address to check. Kept for the compat routes, the API and the importer; nothing contacts it.</summary>
    [MaxLength(2000)]
    public string? PingUrl { get; set; }

    public TabTimeout Timeout { get; set; }

    public int TimeoutMs { get; set; }

    /// <summary>Load the tab's content when the portal opens.</summary>
    public bool Preload { get; set; }

    /// <summary>How much an iframe tab's app may do inside HomePort. New tabs, imported ones included, are Recommended.</summary>
    public IframeSecurity IframeSecurity { get; set; } = IframeSecurity.Recommended;

    /// <summary>Space-separated <c>sandbox</c> tokens, for <see cref="IframeSecurity.Custom"/> only.</summary>
    [MaxLength(1000)]
    public string? IframeSandbox { get; set; }

    /// <summary>Space-separated <c>allow</c> features, for <see cref="IframeSecurity.Custom"/> only.</summary>
    [MaxLength(1000)]
    public string? IframeAllow { get; set; }

    /// <summary>The <c>referrerpolicy</c>, for <see cref="IframeSecurity.Custom"/> only; empty for the page's default.</summary>
    [MaxLength(40)]
    public string? IframeReferrerPolicy { get; set; }

    /// <summary>Who manages the tab: people in HomePort, or a service integration such as Rigging.</summary>
    public ItemOwner Owner { get; set; }

    /// <summary>The owner's own name for it, for example a Rigging app id. Null for HomePort's own tabs.</summary>
    [MaxLength(100)]
    public string? OwnerRef { get; set; }

    /// <summary>The same values in a row of its own, for a page that changes what it shows before it's saved.</summary>
    public Tab Copy() => (Tab)MemberwiseClone();
}
