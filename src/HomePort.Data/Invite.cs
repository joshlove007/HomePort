using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;

namespace HomePort.Data;

/// <summary>
/// An invite code of the Invites plugin. The code itself is never stored, only <see cref="CodeHash"/>; whoever redeems
/// it gets a local account in <see cref="GroupId"/>. Organizr's <c>invites</c> rows are imported into this table.
/// </summary>
public sealed class Invite
{
    public int Id { get; set; }

    /// <summary>SHA-256 of the normalised code (<see cref="HashOf"/>), lower-case hex.</summary>
    [MaxLength(64)]
    public string CodeHash { get; set; } = string.Empty;

    /// <summary>Who it's for, as the person who made it wrote it (Organizr's <c>username</c>).</summary>
    [MaxLength(100)]
    public string? Name { get; set; }

    /// <summary>Where it was emailed; the account it creates gets this address.</summary>
    [MaxLength(254)]
    public string? Email { get; set; }

    /// <summary>The group the new account joins; never Admin, Co-Admin or Guest.</summary>
    public int GroupId { get; set; }

    public int MaxUses { get; set; } = 1;

    public int UseCount { get; set; }

    public DateTime Created { get; set; }

    /// <summary>Null never expires (imported invites).</summary>
    public DateTime? Expires { get; set; }

    /// <summary>Not a foreign key, so the invite (and its history) survives deleting its maker.</summary>
    public int? CreatedByUserId { get; set; }

    [MaxLength(100)]
    public string? CreatedByName { get; set; }

    public DateTime? LastUsed { get; set; }

    /// <summary>The user name of the account the last use created.</summary>
    [MaxLength(100)]
    public string? LastUsedBy { get; set; }

    /// <summary><c>homeport</c>, or Organizr's <c>type</c> (<c>plex</c>, <c>emby</c>) for imported invites.</summary>
    [MaxLength(20)]
    public string Type { get; set; } = HomePortType;

    public const string HomePortType = "homeport";

    public bool IsUsedUp => UseCount >= MaxUses;

    public bool IsExpired(DateTime now) => Expires is { } expires && expires <= now;

    /// <summary>
    /// The stored form of a code: letters and digits only (spaces and dashes people type are dropped), upper case,
    /// SHA-256 as hex. Codes are long random strings, so a fast hash is enough.
    /// </summary>
    public static string HashOf(string code)
    {
        var normalized = Normalize(code);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public static string Normalize(string code) =>
        string.Concat(code.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
}
