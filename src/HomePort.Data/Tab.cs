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
    /// Experimental, only for <see cref="TabType.NewWindow"/>: open the app in the portal's own window instead of a new
    /// one (the gate can add a HomePort button to it). Organizr-compatible routes keep reporting type 2.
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

    /// <summary>Show on the splash/launcher grid.</summary>
    public bool Splash { get; set; }

    /// <summary>Show up/down status using <see cref="PingUrl"/>.</summary>
    public bool Ping { get; set; }

    [MaxLength(2000)]
    public string? PingUrl { get; set; }

    public TabTimeout Timeout { get; set; }

    public int TimeoutMs { get; set; }

    /// <summary>Load the tab's content when the portal opens.</summary>
    public bool Preload { get; set; }
}
