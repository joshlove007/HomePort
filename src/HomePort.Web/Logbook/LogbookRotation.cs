using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Logbook;

/// <summary>A rotation accepted (or accepted before): the new key, and when the old one stops verifying.</summary>
internal sealed record RotationAccepted(string KeyId, int Generation, DateTime OldKeyRetires);

/// <summary>A refused rotation; <paramref name="RetryAt"/> is set while a key still drains.</summary>
internal sealed record RotationRefusal(int Status, string Code, string Title, DateTime? RetryAt = null);

/// <summary>Replacing a source's signing key (docs/logbook-events.md §6.1).</summary>
internal static class LogbookRotation
{
    public static readonly TimeSpan Drain = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ExpiresAhead = TimeSpan.FromMinutes(10);

    /// <summary>HomePort's own note of a rotation in the Logbook.</summary>
    public const string RotatedType = "io.homeport.logbook.source.rotated.v1";

    // Revoking ends every key at once, a draining one included (§6.3).
    public static bool IsDraining(LogbookSource source, DateTime now) =>
        source.State == LogbookSourceState.Approved && source.PreviousKey is not null && source.PreviousKeyRetires > now;

    /// <summary>The latest event time the draining key still signs for: the rotation's time plus the skew intake allows.</summary>
    public static DateTime Cutoff(LogbookSource source) => source.PreviousKeyRetires!.Value - Drain + LogbookIntake.FutureSkew;

    /// <summary>Steps 6 to 13, in one write-locked transaction.</summary>
    public static async Task<(RotationAccepted? Accepted, RotationRefusal? Refusal)> RotateAsync(
        AdminCall call, int sourceId, string installId, string homeportId, ReadOnlyMemory<byte> body, LogbookSignature? signature,
        CancellationToken cancellationToken)
    {
        var db = call.Db;
        var now = call.Now;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await SaveCheck.RefusalAsync(db, cancellationToken) is not null)
        {
            return Refused(StatusCodes.Status401Unauthorized, "auth.token-refused", "The token was refused.");
        }

        var source = await db.LogbookSources.FirstOrDefaultAsync(s => s.Id == sourceId, cancellationToken);
        if (source is not { State: LogbookSourceState.Approved })
        {
            return Refused(StatusCodes.Status403Forbidden, "source-revoked", "An Admin revoked this source.");
        }

        var hash = SHA256.HashData(body.Span);
        if (signature is not null && source.RotationHash?.AsSpan().SequenceEqual(hash) == true && Signed(signature, source.PreviousKey!, body))
        {
            return (new RotationAccepted(LogbookKeys.KeyId(source.CurrentKey), source.Generation, source.PreviousKeyRetires!.Value), null);
        }

        if (signature is null || !Signed(signature, source.CurrentKey, body))
        {
            return Refused(StatusCodes.Status400BadRequest, "bad-signature", "The signature doesn't verify with the source's current key.");
        }

        if (Parse(body) is not { } request || request.HomeportId != homeportId)
        {
            return Refused(StatusCodes.Status400BadRequest, "invalid-envelope", "The rotation isn't in the contract's exact form.");
        }

        if (request.Source != source.Source || source.Source != $"{source.Kind}://{installId}" || request.OldKeyId != LogbookKeys.KeyId(source.CurrentKey))
        {
            return Refused(StatusCodes.Status400BadRequest, "source-mismatch", "The rotation isn't for this source and its current key.");
        }

        if (request.Expires < now || request.Expires > now + ExpiresAhead)
        {
            return Refused(StatusCodes.Status400BadRequest, "rotation-expired", "The rotation expired, or expires too far ahead. Check the clock.");
        }

        var keyId = LogbookKeys.KeyId(request.NewKey);
        if (await db.LogbookKeys.AnyAsync(k => k.KeyId == keyId, cancellationToken))
        {
            return Refused(StatusCodes.Status409Conflict, "key-reused", "That key was registered before. Make a new one.");
        }

        if (IsDraining(source, now))
        {
            return (null, new RotationRefusal(StatusCodes.Status409Conflict, "rotation-in-progress", "The last rotation's old key still drains.",
                source.PreviousKeyRetires));
        }

        if (request.Generation != source.Generation + 1)
        {
            return Refused(StatusCodes.Status409Conflict, "rotation-conflict", "The generation isn't the next one. Read the status.");
        }

        source.PreviousKey = source.CurrentKey;
        source.PreviousKeyRetires = now + Drain;
        source.CurrentKey = request.NewKey;
        source.RotationHash = hash;
        source.Generation = request.Generation;
        db.LogbookKeys.Add(new LogbookKey { KeyId = keyId, SourceId = source.Id });
        db.LogbookEntries.Add(Note(source.Source, RotatedType, "warning", now, new { keyId, generation = source.Generation }));
        AdminAudit.Add(call, "logbook.source.rotate", AdminAudit.Describe("Logbook source", source.Id, source.Source));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return (new RotationAccepted(keyId, source.Generation, source.PreviousKeyRetires.Value), null);
    }

    /// <summary>A note of HomePort's own about a source: no key or signature.</summary>
    public static LogbookEntry Note(string source, string type, string severity, DateTime now, object data) => new()
    {
        Source = source,
        EventId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        Type = type,
        Time = now,
        Received = now,
        Severity = severity,
        Body = JsonSerializer.SerializeToUtf8Bytes(new { data }),
        KeyId = string.Empty,
        Signature = string.Empty,
        Notify = LogbookNotify.None,
    };

    private sealed record Request(string HomeportId, string Source, string OldKeyId, byte[] NewKey, int Generation, DateTime Expires);

    private static Request? Parse(ReadOnlyMemory<byte> body)
    {
        using var document = LogbookJson.Read(body);
        if (document is null ||
            LogbookJson.Members(document.RootElement, ["homeportId", "source", "oldKeyId", "newPublicKey", "generation", "expires"]) is not { } members ||
            LogbookJson.Text(members["homeportId"]) is not { } homeportId ||
            LogbookJson.Text(members["source"]) is not { } source || !LogbookSources.IsSourceName(source) ||
            LogbookJson.Text(members["oldKeyId"]) is not { Length: 22 } oldKeyId || !Base64Url.IsValid(oldKeyId) ||
            LogbookJson.Text(members["newPublicKey"]) is not { } keyText ||
            LogbookKeys.ReadPublicKey(keyText) is not { } key || members["generation"].ValueKind != JsonValueKind.Number ||
            LogbookJson.Text(members["expires"]) is not { } expires ||
            !DateTime.TryParseExact(expires, LogbookEvent.TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var until))
        {
            return null;
        }

        return new Request(homeportId, source, oldKeyId, key, members["generation"].GetInt32(), until);
    }

    private static bool Signed(LogbookSignature signature, byte[] key, ReadOnlyMemory<byte> body) =>
        signature.KeyId == LogbookKeys.KeyId(key) && signature.Verifies(key, "logbook/key-rotation/v1\n"u8, body.Span);

    private static (RotationAccepted?, RotationRefusal?) Refused(int status, string code, string title) => (null, new RotationRefusal(status, code, title));
}
