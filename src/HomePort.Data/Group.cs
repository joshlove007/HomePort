using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HomePort.Data;

public sealed class Group
{
    /// <summary>The Organizr-compatible level (0 Admin ... 999 Guest), always set explicitly. See <see cref="GroupLevels"/>.</summary>
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    [Range(0, GroupLevels.Max)]
    public int Id { get; set; }

    [MaxLength(50)]
    public required string Name { get; set; }

    [MaxLength(1000)]
    public string? Image { get; set; }

    /// <summary>The group new users get. Only one group has it.</summary>
    public bool IsDefault { get; set; }
}
