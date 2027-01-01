namespace HomePort.Data;

/// <summary>Writes what the shared accounts code did to HomePort's audit log, saved with the change itself.</summary>
public sealed class IdentityAudit : IIdentityAudit
{
    public void Add(IIdentityDb db, IdentityAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(entry);
        ((HomePortDb)db).AuditLog.Add(new AuditEntry
        {
            Time = entry.Time,
            Action = entry.Action,
            UserId = entry.UserId,
            Username = entry.Username,
            Detail = entry.Detail,
            Via = entry.Via,
            SessionId = entry.SessionId,
        });
    }
}
