using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>How an announcement looks: a blue note, an amber warning or a red banner for something that blocks people.</summary>
public enum AnnouncementSeverity
{
    Info,
    Warning,
    Critical,
}

/// <summary>A banner admins put at the top of the portal for a while (Admin > Portal > Announcements).</summary>
public sealed class Announcement
{
    public int Id { get; set; }

    [MaxLength(120)]
    public required string Title { get; set; }

    /// <summary>Short text in HomePort's markdown-lite (bold, italic, code, links, lists); never raw HTML.</summary>
    [MaxLength(2000)]
    public string Text { get; set; } = string.Empty;

    public AnnouncementSeverity Severity { get; set; }

    /// <summary>When it starts showing; null means at once.</summary>
    public DateTime? Starts { get; set; }

    /// <summary>When it stops showing; null means until it's deleted.</summary>
    public DateTime? Ends { get; set; }

    /// <summary>The groups (ids) that see it; empty means everyone signed in.</summary>
    public List<int> GroupIds { get; set; } = [];

    /// <summary>Also shown on the sign-in page and to guests. Only for announcements meant for everyone.</summary>
    public bool Public { get; set; }

    /// <summary>People may close it; it then stays closed for them (<see cref="AnnouncementDismissal"/>).</summary>
    public bool Dismissible { get; set; } = true;

    public DateTime Created { get; set; }

    public DateTime Updated { get; set; }
}

/// <summary>Someone closed an announcement; it no longer shows for them.</summary>
public sealed class AnnouncementDismissal
{
    public int AnnouncementId { get; set; }

    public int UserId { get; set; }

    public DateTime Time { get; set; }
}
