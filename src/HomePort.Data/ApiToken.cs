using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;

namespace HomePort.Data;

/// <summary>
/// A scoped API token for scripts (a HomePort extra, not in Organizr). The token itself is shown once when it's made
/// and never stored, only <see cref="TokenHash"/>. It works on the Organizr-compatible API for its
/// <see cref="Scopes"/> until it expires or is revoked, and only while its owner is still an enabled Admin.
/// </summary>
public sealed class ApiToken
{
    public int Id { get; set; }

    /// <summary>What it's for, as the admin wrote it ("NAS secret rotation").</summary>
    [MaxLength(60)]
    public required string Name { get; set; }

    /// <summary>SHA-256 of the whole token (<see cref="HashOf"/>), lower-case hex. Unique.</summary>
    [MaxLength(64)]
    public required string TokenHash { get; set; }

    /// <summary>
    /// The token's first <see cref="PrefixLength"/> characters (<c>hp_</c> and three of its 43 random ones), so the admin
    /// page can tell tokens apart. Far too little of it to matter. Null for tokens made before it was kept.
    /// </summary>
    [MaxLength(PrefixLength)]
    public string? Prefix { get; set; }

    public const int PrefixLength = 6;

    /// <summary>Space-separated scope names (<c>config:read config:write</c>).</summary>
    [MaxLength(200)]
    public required string Scopes { get; set; }

    /// <summary>The admin who made it. Deleting the account deletes its tokens.</summary>
    public int UserId { get; set; }

    public User? User { get; set; }

    public DateTime Created { get; set; }

    /// <summary>Always set: a token never lives longer than a year.</summary>
    public DateTime Expires { get; set; }

    /// <summary>Kept to about a minute; written off the request path.</summary>
    public DateTime? LastUsed { get; set; }

    /// <summary>When it was revoked; null while it's not.</summary>
    public DateTime? Revoked { get; set; }

    public static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
