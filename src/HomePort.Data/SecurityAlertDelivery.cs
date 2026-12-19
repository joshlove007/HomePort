using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>One security alert sent (or not) through one channel. Never holds the alert's payload or a secret.</summary>
public sealed class SecurityAlertDelivery
{
    public long Id { get; set; }

    public DateTime Time { get; set; }

    /// <summary>The event's key: <c>new-admin</c>, <c>failed-signins</c>, <c>new-device</c>, <c>protection-off</c>, <c>import</c> or <c>test</c>.</summary>
    [MaxLength(30)]
    public required string Event { get; set; }

    /// <summary>The alert's one-line title, as sent.</summary>
    [MaxLength(200)]
    public required string Title { get; set; }

    /// <summary><c>email</c>, <c>webhook</c> or <c>ntfy</c>.</summary>
    [MaxLength(20)]
    public required string Channel { get; set; }

    public bool Delivered { get; set; }

    public int Attempts { get; set; }

    /// <summary>What happened, in words: "Sent to 2 admins", "HTTP 500", "Address not allowed".</summary>
    [MaxLength(200)]
    public string Detail { get; set; } = string.Empty;
}
