using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

public enum LogbookSourceState
{
    Pending,
    Approved,
    Revoked,
}

/// <summary>
/// A Logbook sender's registration (docs/logbook-events.md §5): one install of an app, paired with one
/// <c>logbook:write</c> token and the public key it signs with. It's live while pending or approved and its token works;
/// a token that's gone (revoked, expired or cleared) ends it.
/// </summary>
public sealed class LogbookSource
{
    public int Id { get; set; }

    /// <summary><c>&lt;kind&gt;://&lt;install id&gt;</c>.</summary>
    [MaxLength(60)]
    public required string Source { get; set; }

    /// <summary>The sender kind, from the token's owner (<c>rigging</c>, <c>ship</c>).</summary>
    [MaxLength(16)]
    public required string Kind { get; set; }

    /// <summary>What the source calls itself: its words, not HomePort's.</summary>
    [MaxLength(256)]
    public required string Name { get; set; }

    /// <summary>Where people open the source; links in its events start here.</summary>
    [MaxLength(256)]
    public required string SourceUrl { get; set; }

    /// <summary>The token it sends with; null once that token was cleared.</summary>
    public int? TokenId { get; set; }

    public ApiToken? Token { get; set; }

    public LogbookSourceState State { get; set; }

    /// <summary>The key it registered with (SubjectPublicKeyInfo DER), so a repeated registration is recognised.</summary>
    public required byte[] RegisteredKey { get; set; }

    /// <summary>The key it signs with now.</summary>
    public required byte[] CurrentKey { get; set; }

    /// <summary>0 at registration; each key rotation adds 1.</summary>
    public int Generation { get; set; }

    /// <summary>The key before the last rotation; it verifies earlier events until <see cref="PreviousKeyRetires"/>.</summary>
    public byte[]? PreviousKey { get; set; }

    public DateTime? PreviousKeyRetires { get; set; }

    /// <summary>SHA-256 of the last accepted rotation's body, so a retry of it gets the same answer.</summary>
    public byte[]? RotationHash { get; set; }

    public DateTime Registered { get; set; }

    public DateTime? Approved { get; set; }

    /// <summary>When HomePort last took a new heartbeat from it.</summary>
    public DateTime? LastHeard { get; set; }

    /// <summary>How many events its last heartbeat said were still queued.</summary>
    public int? Queued { get; set; }

    /// <summary>When HomePort warned that it had gone quiet; null once heard again.</summary>
    public DateTime? SilentSince { get; set; }
}

/// <summary>Every Logbook signing key ever registered, so none is used twice, by anyone.</summary>
public sealed class LogbookKey
{
    [Key]
    [MaxLength(22)]
    public required string KeyId { get; set; }

    public int SourceId { get; set; }
}
