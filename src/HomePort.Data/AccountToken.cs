using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>
/// A single-use link sent by email: a password reset for an existing account, or a self-registration waiting for its
/// email address to be confirmed (the account only exists once it is). Only a SHA-256 hash of the token is stored, so
/// a copy of the database can't be used to reset anyone's password. The row is deleted when the link is used.
/// </summary>
public sealed class AccountToken
{
    public const string ResetPurpose = "reset";
    public const string RegisterPurpose = "register";

    public int Id { get; set; }

    /// <summary><see cref="ResetPurpose"/> or <see cref="RegisterPurpose"/>.</summary>
    [MaxLength(20)]
    public required string Purpose { get; set; }

    /// <summary>SHA-256 of the token, lower-case hex. Unique.</summary>
    [MaxLength(64)]
    public required string TokenHash { get; set; }

    /// <summary>The account a reset is for; null for a registration.</summary>
    public int? UserId { get; set; }

    public User? User { get; set; }

    /// <summary>Where the link was sent. A reset stops working once the account's email changes.</summary>
    [MaxLength(254)]
    public required string Email { get; set; }

    /// <summary>A reset only works while the account's <see cref="User.SecurityStamp"/> is still this one.</summary>
    [MaxLength(64)]
    public string? SecurityStamp { get; set; }

    /// <summary>The user name a registration asked for.</summary>
    [MaxLength(100)]
    public string? Username { get; set; }

    /// <summary>A registration's password, already hashed the way <see cref="User.PasswordHash"/> is.</summary>
    [MaxLength(500)]
    public string? PasswordHash { get; set; }

    public DateTime Created { get; set; }

    public DateTime Expires { get; set; }
}
