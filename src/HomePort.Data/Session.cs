using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>A server-side sign-in session. The cookie only carries its id, so it can be revoked at any time.</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(ProviderSid))]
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

    /// <summary>
    /// The lock screen is on (Organizr's <c>POST /api/v2/users/lock</c>): the session counts as signed out everywhere,
    /// but keeps its cookie until the account's password unlocks it again. Not the same as <see cref="User.Locked"/>.
    /// </summary>
    public bool ScreenLocked { get; set; }

    /// <summary>How it was signed in (<c>local</c>, <c>ldap</c>, <c>oidc:entra</c>, ...). Null for older and imported sessions.</summary>
    [MaxLength(50)]
    public string? Method { get; set; }

    /// <summary>
    /// When the person's password expires, as Active Directory said while they signed in with it (UTC). Null for other
    /// sign-ins, other directories and passwords that never expire. A single sign-on whose ID token says when
    /// (<c>ship_pwd_expires_at</c>) sets it too. Only the portal's expiry banner reads it.
    /// </summary>
    public DateTime? PasswordExpires { get; set; }

    /// <summary>Single sign-on only: the ID token's <c>amr</c> values (RFC 8176), space separated. Null when it had none.</summary>
    [MaxLength(200)]
    public string? Amr { get; set; }

    /// <summary>Single sign-on only: the ID token's <c>acr</c>.</summary>
    [MaxLength(200)]
    public string? Acr { get; set; }

    /// <summary>Single sign-on only: when the person last proved who they are at the provider (<c>auth_time</c>), refreshed by a re-check.</summary>
    public DateTime? AuthTime { get; set; }

    /// <summary>
    /// Single sign-on only: the provider's session id (<c>sid</c>), which its logout requests name. One longer than 200
    /// characters is kept as <c>sha256:</c> and its hash (<c>OidcSessionInfo.StoredSid</c>).
    /// </summary>
    [MaxLength(200)]
    public string? ProviderSid { get; set; }

    /// <summary>
    /// Who checked the second step of this sign-in: <c>provider</c> (the identity provider said so in <c>amr</c> or
    /// <c>acr</c>), <c>homeport</c> (HomePort's own code) or null (nobody, or a session from before this was recorded).
    /// </summary>
    [MaxLength(20)]
    public string? SecondFactor { get; set; }

    /// <summary>
    /// Single sign-on only, and only while the provider's "sign out at the provider too" is on: the raw ID token,
    /// encrypted with Data Protection, sent back as <c>id_token_hint</c> when this session signs out.
    /// </summary>
    public string? IdTokenHint { get; set; }

    /// <summary>Single sign-on only: when the provider last confirmed this session (the sign-in or a re-check).</summary>
    public DateTime? ProviderCheckedAt { get; set; }

    /// <summary>
    /// The provider this session's holder last signed in at again, with a second step, to confirm a sensitive action
    /// (<c>OidcConfirm</c>), and when. Null when they never did.
    /// </summary>
    [MaxLength(50)]
    public string? ConfirmedProvider { get; set; }

    public DateTime? ConfirmedAt { get; set; }
}
