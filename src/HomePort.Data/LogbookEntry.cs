using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>
/// An accepted Logbook event (docs/logbook-events.md §7.2), and its acceptance record: <c>(source, id)</c> is unique, so
/// a retry is never stored twice. The signed bytes are kept, so the signature can be checked again.
/// </summary>
public sealed class LogbookEntry
{
    public long Id { get; set; }

    [MaxLength(60)]
    public required string Source { get; set; }

    [MaxLength(32)]
    public required string EventId { get; set; }

    [MaxLength(120)]
    public required string Type { get; set; }

    [MaxLength(256)]
    public string? Subject { get; set; }

    /// <summary>When it happened, by the source's clock.</summary>
    public DateTime Time { get; set; }

    public DateTime Received { get; set; }

    /// <summary><c>info</c>, <c>warning</c> or <c>alert</c>.</summary>
    [MaxLength(7)]
    public required string Severity { get; set; }

    /// <summary>The source already notified its own people (<c>"delivered": "source"</c>).</summary>
    public bool DeliveredBySource { get; set; }

    /// <summary><c>integration</c> or <c>tier0</c> for the exceptions HomePort always sends; else null.</summary>
    [MaxLength(11)]
    public string? Critical { get; set; }

    public required byte[] Body { get; set; }

    [MaxLength(22)]
    public required string KeyId { get; set; }

    [MaxLength(86)]
    public required string Signature { get; set; }
}

/// <summary>A heartbeat id already taken, kept until its window has passed. Heartbeats aren't Logbook entries.</summary>
public sealed class LogbookHeartbeat
{
    public long Id { get; set; }

    [MaxLength(60)]
    public required string Source { get; set; }

    [MaxLength(32)]
    public required string EventId { get; set; }

    public DateTime Until { get; set; }
}
