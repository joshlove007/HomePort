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

    /// <summary>
    /// What it's for, as the admin wrote it ("NAS secret rotation"), at most 60 characters. An agent token's name is
    /// "&lt;agent&gt; for &lt;admin&gt;" ("Claude Code on josh-pc for josh"), which can be longer.
    /// </summary>
    [MaxLength(130)]
    public required string Name { get; set; }

    /// <summary><see cref="KindScript"/> (made for a script), <see cref="KindAgent"/> (for an AI agent), <see cref="KindService"/> (a service integration such as Rigging).</summary>
    [MaxLength(10)]
    public string Kind { get; set; } = KindScript;

    public const string KindScript = "script";

    public const string KindAgent = "agent";

    public const string KindService = "service";

    /// <summary>For an agent or service token, what runs it ("Claude Code on josh-pc", "Rigging on nas"); null for a script token.</summary>
    [MaxLength(60)]
    public string? AgentName { get; set; }

    /// <summary>
    /// The only owner whose items (<see cref="Tab.Owner"/>, <see cref="GatedApp.Owner"/>) this token may change, stored
    /// as its lower-case name (<c>rigging</c>, <c>external</c>); what it creates belongs to that owner. Null: no limit
    /// beyond its scopes. Service tokens always have one.
    /// </summary>
    [MaxLength(10)]
    public string? OwnerScope { get; set; }

    /// <summary>
    /// When an Admin let Rigging's service token change Rigging's own tabs, categories and gated apps without an
    /// approval (docs/admin-api.md#apply-without-approval); null while it can't, which is the default.
    /// </summary>
    public DateTime? TrustedSince { get; set; }

    /// <summary>
    /// Space-separated networks (CIDR) the token may be used from, for example <c>192.168.1.0/24</c>. Null: anywhere.
    /// </summary>
    [MaxLength(500)]
    public string? AllowedNetworks { get; set; }

    /// <summary>The client address of its last use, written with <see cref="LastUsed"/>.</summary>
    [MaxLength(45)]
    public string? LastUsedFrom { get; set; }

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

    /// <summary>
    /// When it ends: at most a year ahead, or <see cref="Never"/> for a service token limited to networks that an Admin
    /// chose to keep for good.
    /// </summary>
    public DateTime Expires { get; set; }

    /// <summary>
    /// <see cref="Expires"/> of a token that never expires: a date past every other, so "still works" and "ends soon"
    /// queries need nothing special. Never shown as a date (the API answers null).
    /// </summary>
    public static readonly DateTime Never = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    public bool NeverExpires => Expires == Never;

    /// <summary>Kept to about a minute; written off the request path.</summary>
    public DateTime? LastUsed { get; set; }

    /// <summary>When it was revoked; null while it's not.</summary>
    public DateTime? Revoked { get; set; }

    public static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
