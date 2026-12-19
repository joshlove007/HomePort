using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>One message of the Chat plugin. Plain text; whatever shows it must encode it (Organizr's <c>chatroom</c>).</summary>
public sealed class ChatMessage
{
    public long Id { get; set; }

    public DateTime Time { get; set; }

    /// <summary>Not a foreign key, so messages survive deleting their author (like <see cref="AuditEntry"/>).</summary>
    public int? UserId { get; set; }

    /// <summary>The author's name at the time.</summary>
    [MaxLength(100)]
    public string Username { get; set; } = string.Empty;

    [MaxLength(2000)]
    public string Text { get; set; } = string.Empty;
}
