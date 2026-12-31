using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HomePort.Data;

/// <summary>
/// A person as SHIP last described them: HomePort's copy of the directory feed, kept so a restart or an unreachable SHIP
/// doesn't lose what is known. Only the feed writes it; <see cref="ShipAccount"/> says which account it stands for.
/// </summary>
public sealed class ShipPersonRow
{
    /// <summary>The longest text the copy holds, and the longest the feed's reader accepts. Longer than an account's own columns, so nothing is cut.</summary>
    public const int TextLimit = 320;

    /// <summary>The directory's objectGUID.</summary>
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; }

    [MaxLength(TextLimit)]
    public required string Username { get; set; }

    [MaxLength(TextLimit)]
    public string? DisplayName { get; set; }

    [MaxLength(TextLimit)]
    public string? Email { get; set; }

    public bool Enabled { get; set; }

    /// <summary>Locked out in the directory: blocks new sign-ins there, ends nothing here.</summary>
    public bool Locked { get; set; }

    /// <summary>When SHIP says the person last changed.</summary>
    public DateTime? ChangedAt { get; set; }

    /// <summary>First missing from a full answer, without SHIP saying they were removed. Null while they're listed.</summary>
    public DateTime? MissingSince { get; set; }

    /// <summary>
    /// Why they count as removed (<see cref="ShipReasons"/>): kept until it's been acted on, so a restart in between can't
    /// lose it. Any value, a newer version's included, means removed.
    /// </summary>
    [MaxLength(ShipReasons.Limit)]
    public string? RemovedReason { get; set; }
}

/// <summary>A group as SHIP last described it. One that disappears stays, with its members, until an Admin accepts that.</summary>
public sealed class ShipGroupRow
{
    /// <summary>The directory's objectGUID.</summary>
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; }

    /// <summary>Null for a <see cref="Hidden"/> group.</summary>
    [MaxLength(ShipPersonRow.TextLimit)]
    public string? Name { get; set; }

    /// <summary>SHIP only lists it because it's inside another group.</summary>
    public bool Hidden { get; set; }

    public DateTime? MissingSince { get; set; }

    /// <summary>What SHIP said about it (<see cref="ShipReasons"/>). A group inside another that SHIP says is gone was taken out, once its parent no longer names it.</summary>
    [MaxLength(ShipReasons.Limit)]
    public string? RemovedReason { get; set; }
}

/// <summary>
/// Someone, or a group, directly in a group. No foreign keys: SHIP can name a group's members before it lists them, and
/// the link to a missing group must outlive that group's absence.
/// </summary>
public sealed class ShipGroupMember
{
    public Guid GroupId { get; set; }

    public Guid MemberId { get; set; }

    public bool IsGroup { get; set; }
}

/// <summary>
/// What following SHIP did to an account, and how it was before, so turning it off can put it back. Written complete the
/// first time an account is touched: for an account that existed, a null name or address means it had none.
/// </summary>
public sealed class ShipAccount
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int UserId { get; set; }

    /// <summary>The person in SHIP; null for an account nobody there matched.</summary>
    public Guid? ShipId { get; set; }

    /// <summary>Made for someone in SHIP, so there is no "before".</summary>
    public bool Added { get; set; }

    public int? BeforeGroupId { get; set; }

    public bool? BeforeDisabled { get; set; }

    [MaxLength(100)]
    public string? BeforeUsername { get; set; }

    [MaxLength(200)]
    public string? BeforeDisplayName { get; set; }

    [MaxLength(254)]
    public string? BeforeEmail { get; set; }

    /// <summary>
    /// Why following SHIP disabled the account (<see cref="ShipReasons"/>); null when it didn't. An unknown value (from a
    /// newer version, after a rollback) still means it did.
    /// </summary>
    [MaxLength(ShipReasons.Limit)]
    public string? BlockedReason { get; set; }

    /// <summary>When the account last lost its access or a better level, for the limit on losses in an hour.</summary>
    public DateTime? LastLossAt { get; set; }
}

/// <summary>The values of the reason columns. Text, never parsed: a value this version doesn't know must not break it.</summary>
public static class ShipReasons
{
    public const int Limit = 20;

    /// <summary>Disabled in SHIP.</summary>
    public const string Disabled = "disabled";

    /// <summary>SHIP says the person or group was deleted.</summary>
    public const string Deleted = "deleted";

    /// <summary>Still in the directory, but no longer shared with HomePort.</summary>
    public const string OutOfScope = "out-of-scope";

    /// <summary>Missing from two full answers, without SHIP saying why.</summary>
    public const string Missing = "missing";

    /// <summary>In none of the linked groups.</summary>
    public const string NoGroup = "no-group";

    /// <summary>Nobody in SHIP matched the account when HomePort started following it.</summary>
    public const string Unmatched = "unmatched";

    /// <summary>Turning it off put the account back to disabled. It comes back when HomePort follows SHIP again and SHIP gives access.</summary>
    public const string TurnedOff = "turned-off";
}
