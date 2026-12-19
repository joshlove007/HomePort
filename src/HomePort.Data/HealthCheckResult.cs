using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>One check of one service by the HealthChecks plugin, and whether its ping got through.</summary>
public sealed class HealthCheckResult
{
    public long Id { get; set; }

    public DateTime Time { get; set; }

    /// <summary>The check's id at healthchecks.io (or the self-hosted server), as configured.</summary>
    [MaxLength(100)]
    public string Uuid { get; set; } = string.Empty;

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    public bool Up { get; set; }

    /// <summary>What was seen, in words: "HTTP 200", "No answer within 10 seconds", "Address not allowed".</summary>
    [MaxLength(200)]
    public string Detail { get; set; } = string.Empty;

    /// <summary>Whether the ping server took the success or failure ping.</summary>
    public bool Pinged { get; set; }

    public int DurationMs { get; set; }
}
