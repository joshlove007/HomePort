using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

public sealed class User
{
    /// <summary>Kept from Organizr on import (its session tokens carry it as <c>userID</c>).</summary>
    public int Id { get; set; }

    /// <summary>Unique, compared case-insensitively.</summary>
    [MaxLength(100)]
    public required string Username { get; set; }

    /// <summary>
    /// The address Organizr's forward auth reports for a guest with a stale session cookie (docs/spec/api/auth.md). No
    /// account may have it, so <c>X-Organizr-Email</c> never makes a guest look like a person or the other way round.
    /// </summary>
    public const string GuestEmail = "guest@guest.com";

    /// <summary>Compared case-insensitively. Imported users may have a <c>@placeholder.eml</c> address. Never <see cref="GuestEmail"/>.</summary>
    [MaxLength(254)]
    public string? Email { get; set; }

    /// <summary>Null for accounts that can only sign in through a directory or SSO. Imported bcrypt hashes stay as they are until the next sign-in.</summary>
    [MaxLength(500)]
    public string? PasswordHash { get; set; }

    /// <summary>The group level (<see cref="Group.Id"/>). Not a foreign key: imported data can hold orphans.</summary>
    public int GroupId { get; set; } = GroupLevels.User;

    /// <summary>Avatar: absolute URL or a path under the data folder.</summary>
    [MaxLength(1000)]
    public string? Image { get; set; }

    /// <summary>Lock screen engaged; the session must be unlocked with the password.</summary>
    public bool Locked { get; set; }

    /// <summary>Can't sign in at all.</summary>
    public bool Disabled { get; set; }

    public DateTime Created { get; set; }

    /// <summary>Whether <paramref name="email"/> is <see cref="GuestEmail"/>, whatever its case or surrounding spaces.</summary>
    public static bool IsReservedEmail(string? email) => string.Equals(email?.Trim(), GuestEmail, StringComparison.OrdinalIgnoreCase);

    public DateTime? LastLogin { get; set; }

    /// <summary>
    /// SHA-256 hashes (hex, space separated) of the unused two-factor recovery codes. The TOTP secret itself is the
    /// secret <c>users.&lt;id&gt;.totpSecret</c> in <see cref="SecretStore"/>.
    /// </summary>
    [MaxLength(1000)]
    public string? TotpRecoveryCodes { get; set; }

    /// <summary>The last TOTP time step accepted, so a code can't be used twice.</summary>
    public long? TotpLastStep { get; set; }

    /// <summary>Where the account came from: <c>local</c>, <c>ldap</c>, <c>oidc</c> or <c>import</c>. Never changed by later edits.</summary>
    [MaxLength(50)]
    public string AuthSource { get; set; } = "local";

    /// <summary>
    /// Whether the username and email were set by a source HomePort trusts (the directory or an import created the
    /// account, or an Admin changed them for someone else), so single sign-on may link to the account by them
    /// automatically. Cleared when the owner or a Co-Admin changes them (docs/spec/auth-and-sso.md §9 item 7).
    /// </summary>
    public bool IdentifiersTrusted { get; set; }

    /// <summary>
    /// Changes whenever something about signing in to this account changes: its password, a "sign out everywhere",
    /// two-factor sign-in turned on, off or reset, or the account locked or disabled. Anything issued earlier (a pending
    /// two-factor challenge) is no longer valid. Use <see cref="RotateSecurityStamp"/> or <see cref="NewSecurityStamp"/>.
    /// </summary>
    [MaxLength(64)]
    public string SecurityStamp { get; set; } = NewSecurityStamp();

    public static string NewSecurityStamp() => Guid.NewGuid().ToString("N");

    public void RotateSecurityStamp() => SecurityStamp = NewSecurityStamp();
}
