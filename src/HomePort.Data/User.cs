using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

[Microsoft.EntityFrameworkCore.Index(nameof(DirectoryObjectId), IsUnique = true)]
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

    /// <summary>The name shown for the person (header, menus, greetings), for example AD <c>displayName</c>. Null shows <see cref="Username"/>.</summary>
    [MaxLength(200)]
    public string? DisplayName { get; set; }

    /// <summary>
    /// The long sign-in name, for example AD <c>userPrincipalName</c> or Entra <c>upn</c>. Unique and compared
    /// case-insensitively when set; people may type it at the password sign-in instead of <see cref="Username"/>.
    /// </summary>
    [MaxLength(254)]
    public string? PrincipalName { get; set; }

    /// <summary>
    /// Further email addresses (AD <c>otherMailbox</c>, say), one per line, lower case, without duplicates, never the
    /// primary <see cref="Email"/> or <see cref="GuestEmail"/>. Delivery addresses only: password reset and security
    /// emails go to them as well. They don't identify the account, so several accounts may list the same one.
    /// </summary>
    // SQLite doesn't enforce the length, so the mapping keeps the value its migrations have; OtherEmailsLimit is the bound.
    [MaxLength(4000)]
    public string? OtherEmails { get; set; }

    /// <summary>
    /// A random id the Donate widget tags this person's Stripe checkouts with, so their donation history finds theirs only.
    /// Made on their first donation, never reused: the importer clears it when it gives the row to someone new.
    /// </summary>
    [MaxLength(64)]
    public string? DonorId { get; set; }

    /// <summary>
    /// The directory entry's own id, read during the directory sign-in's bind as the person: Active Directory's
    /// <c>objectGUID</c> or OpenLDAP's <c>entryUUID</c>. It survives renames and moves, so it identifies the person with
    /// certainty. Unique when set.
    /// </summary>
    public Guid? DirectoryObjectId { get; set; }

    /// <summary>An admin explicitly made this account local-only; directory sign-in must not link it again.</summary>
    public bool DirectorySignInDisabled { get; set; }

    /// <summary>
    /// The emergency Admin account for when people sign in with SHIP: signs in only at <c>/signin/local</c>, always with a
    /// password and an authenticator code, never through a directory or single sign-on. At most one account has it, and
    /// nothing that follows a directory may change that account.
    /// </summary>
    public bool IsLocalAccount { get; set; }

    /// <summary>
    /// The most characters <see cref="OtherEmails"/> holds: thousands of addresses. There's no limit on their number; this
    /// only stops a runaway value.
    /// </summary>
    public const int OtherEmailsLimit = 100_000;

    /// <summary>The addresses in <see cref="OtherEmails"/>.</summary>
    public IReadOnlyList<string> OtherEmailList() =>
        string.IsNullOrEmpty(OtherEmails) ? [] : OtherEmails.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The name to show for the person: <see cref="DisplayName"/>, else <see cref="Username"/>.</summary>
    public string NameToShow => string.IsNullOrWhiteSpace(DisplayName) ? Username : DisplayName;

    /// <summary>Null for accounts that can only sign in through a directory or SSO. Imported bcrypt hashes stay as they are until the next sign-in.</summary>
    [MaxLength(500)]
    public string? PasswordHash { get; set; }

    /// <summary>
    /// Whether <see cref="PasswordHash"/> is the copy a directory sign-in saved (true) or a password someone set on
    /// purpose (false). Null for one saved before HomePort recorded this, or imported. A copy only stands in while the
    /// directory can't be reached (docs/spec/auth-and-sso.md §9 item 20).
    /// </summary>
    public bool? PasswordFromDirectory { get; set; }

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

    /// <summary>Where the account came from: <c>local</c>, <c>ldap</c>, <c>oidc</c> or <c>import</c>. An explicit admin conversion to local changes it.</summary>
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
