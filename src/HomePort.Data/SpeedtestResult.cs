using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>One run of the SpeedTest plugin: the link between someone's browser and HomePort.</summary>
public sealed class SpeedtestResult
{
    public long Id { get; set; }

    public DateTime Time { get; set; }

    /// <summary>Not a foreign key, so history survives deleting the user (like <see cref="AuditEntry"/>).</summary>
    public int? UserId { get; set; }

    /// <summary>The user name at the time.</summary>
    [MaxLength(100)]
    public string? Username { get; set; }

    /// <summary>The client's network, never the full address: IPv4 /24 or IPv6 /48, for example <c>203.0.113.0/24</c>.</summary>
    [MaxLength(64)]
    public string? ClientNetwork { get; set; }

    public double DownloadMbps { get; set; }

    public double UploadMbps { get; set; }

    public double PingMs { get; set; }

    public double JitterMs { get; set; }
}
