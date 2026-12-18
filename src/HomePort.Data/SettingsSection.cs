using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>One settings section (for example <c>auth</c> or <c>ui</c>), stored as JSON and bound to a plain C# class.</summary>
public sealed class SettingsSection
{
    [Key]
    [MaxLength(100)]
    public required string Name { get; set; }

    public string Json { get; set; } = "{}";

    public DateTime Updated { get; set; }
}
