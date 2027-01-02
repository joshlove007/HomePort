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

    /// <summary>What happened to its notification (§9); only alerts ever have one.</summary>
    public LogbookNotify Notify { get; set; }

    /// <summary>When its notification (or the summary that counted it) was queued.</summary>
    public DateTime? Notified { get; set; }

    /// <summary>
    /// The entry whose notification counted this held or capped one. On an entry that was sent, its own id: its notification
    /// reached the source's limit and says so.
    /// </summary>
    public long? CountedIn { get; set; }
}

public enum LogbookNotify
{
    /// <summary>Nothing to send.</summary>
    None,

    /// <summary>Waiting for the notifier.</summary>
    Pending,
    Sent,

    /// <summary>Like one sent in the last hour: counted in the next.</summary>
    Held,

    /// <summary>Over the source's hourly limit: counted in the next notification or summary.</summary>
    Capped,

    /// <summary>Held or capped, and counted in a notification since.</summary>
    Reported,

    /// <summary>The kind's alerts were switched off, or no channel was on.</summary>
    Off,

    /// <summary>The source already delivered it.</summary>
    BySource,

    /// <summary>Handed to alert delivery and not finished: a restart hands it over again.</summary>
    Queued,

    /// <summary>Capped, and in a summary that's still being delivered.</summary>
    Reporting,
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
