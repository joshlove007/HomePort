using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>
/// An <c>Idempotency-Key</c> a caller of the admin API sent with a <c>POST</c>, and the answer it got, so the same
/// request sent again (a retry after a timeout) gets the same answer instead of doing the work twice. Kept for a day.
/// Only answers without secrets are stored; endpoints whose answer carries one don't take the header.
/// </summary>
public sealed class IdempotencyKey
{
    public long Id { get; set; }

    /// <summary>Whose key it is: <c>token:12</c> or <c>user:3</c>. Keys of different callers never meet.</summary>
    [MaxLength(40)]
    public required string Caller { get; set; }

    /// <summary>The header's value, as sent (at most 100 printable characters).</summary>
    [MaxLength(100)]
    public required string Key { get; set; }

    /// <summary>SHA-256 of the method, the path and the body, lower-case hex: the same key with another request is refused.</summary>
    [MaxLength(64)]
    public required string RequestHash { get; set; }

    /// <summary>
    /// The answer's status code; null while the first request is still running, and 0 once its change is committed
    /// but before its answer is stored (a retry is told the answer was lost, and nothing runs again).
    /// </summary>
    public int? Status { get; set; }

    /// <summary>The answer's body (JSON), when it had one.</summary>
    public string? Body { get; set; }

    [MaxLength(100)]
    public string? ContentType { get; set; }

    [MaxLength(500)]
    public string? Location { get; set; }

    [MaxLength(100)]
    public string? ETag { get; set; }

    public DateTime Created { get; set; }

    public DateTime Expires { get; set; }
}
