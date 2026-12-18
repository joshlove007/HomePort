using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>
/// Links an SSO identity to a user. Matched only on (provider, issuer, subject), never on username or email, so a
/// rename at the identity provider can't move the link to someone else.
/// </summary>
public sealed class ExternalLogin
{
    public int Id { get; set; }

    [MaxLength(100)]
    public required string Provider { get; set; }

    /// <summary>For Entra ID the tenant's issuer URL.</summary>
    [MaxLength(500)]
    public required string Issuer { get; set; }

    /// <summary>For Entra ID the user's object id (<c>oid</c>).</summary>
    [MaxLength(200)]
    public required string Subject { get; set; }

    public int UserId { get; set; }

    public User? User { get; set; }

    public DateTime Linked { get; set; }
}
