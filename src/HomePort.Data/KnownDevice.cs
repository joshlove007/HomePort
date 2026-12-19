using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>
/// A browser and network an admin has signed in from before (the security alerts' "new device" check): the browser
/// family and system in words plus the network (an IPv4 /24 or IPv6 /64), never the full address or user agent.
/// </summary>
public sealed class KnownDevice
{
    public long Id { get; set; }

    public int UserId { get; set; }

    /// <summary>"Firefox on Windows · 203.0.113.0/24".</summary>
    [MaxLength(200)]
    public required string Key { get; set; }

    public DateTime FirstSeen { get; set; }

    public DateTime LastSeen { get; set; }
}
