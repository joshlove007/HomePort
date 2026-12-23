using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>
/// A principal name or address a directory or single sign-on provider gave an account at its last sync that HomePort left
/// out because another account has it, so the user editor can say why the field doesn't show it. Each sync replaces the
/// rows of its source.
/// </summary>
[PrimaryKey(nameof(UserId), nameof(Source), nameof(Field), nameof(Value))]
public sealed class SyncSkip
{
    public int UserId { get; set; }

    /// <summary>The identity source's key (<c>ldap</c>, or a single sign-on provider's).</summary>
    [MaxLength(64)]
    public required string Source { get; set; }

    /// <summary>The identity field's name.</summary>
    [MaxLength(32)]
    public required string Field { get; set; }

    [MaxLength(320)]
    public required string Value { get; set; }

    public DateTime Time { get; set; }
}
