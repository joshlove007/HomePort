using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>A stored secret, encrypted with Data Protection. Read and write it through <see cref="SecretStore"/> only.</summary>
public sealed class Secret
{
    [Key]
    [MaxLength(200)]
    public required string Name { get; set; }

    public required string ProtectedValue { get; set; }

    public DateTime Updated { get; set; }
}
