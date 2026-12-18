using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>A server-side sign-in session. The cookie only carries its id, so it can be revoked at any time.</summary>
public sealed class Session
{
    /// <summary>Random, URL-safe.</summary>
    [Key]
    [MaxLength(64)]
    public required string Id { get; set; }

    public int UserId { get; set; }

    public User? User { get; set; }

    public DateTime Created { get; set; }

    /// <summary>Absolute end of the session; activity never extends it.</summary>
    public DateTime Expires { get; set; }

    public DateTime LastSeen { get; set; }

    [MaxLength(64)]
    public string? IpAddress { get; set; }

    [MaxLength(500)]
    public string? UserAgent { get; set; }

    public bool Revoked { get; set; }

    /// <summary>How it was signed in (<c>local</c>, <c>ldap</c>, <c>oidc:entra</c>, ...). Null for older and imported sessions.</summary>
    [MaxLength(50)]
    public string? Method { get; set; }
}
