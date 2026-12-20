using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>Who did what. Never put secret values in <see cref="Detail"/>.</summary>
public sealed class AuditEntry
{
    public long Id { get; set; }

    public DateTime Time { get; set; }

    /// <summary>Null for anonymous or system actions. Not a foreign key, so history survives deleting the user.</summary>
    public int? UserId { get; set; }

    /// <summary>The user name at the time, kept for the same reason.</summary>
    [MaxLength(100)]
    public string? Username { get; set; }

    /// <summary>A short dotted key, for example <c>signin.ok</c> or <c>tab.update</c>.</summary>
    [MaxLength(100)]
    public required string Action { get; set; }

    [MaxLength(2000)]
    public string? Detail { get; set; }

    /// <summary>
    /// For a sign-in (<c>signin.ok</c>, <c>signin.oidc</c>), the <see cref="Session"/> it started, so the security
    /// alerts read that session's browser and network. Never shown or exported.
    /// </summary>
    [MaxLength(64)]
    public string? SessionId { get; set; }
}
