using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HomePort.Data;

public static partial class DatabaseSetup
{
    /// <summary>
    /// Clears <see cref="User.GuestEmail"/> from accounts that got it before HomePort reserved it, so no account shares
    /// the identity forward auth reports for a guest with a stale cookie. Runs at every start after the migrations and
    /// changes nothing once the address is gone. Each account it changes gets a <c>user.update</c> audit entry.
    /// </summary>
    /// <returns>How many accounts were changed.</returns>
    internal static async Task<int> ClearReservedEmailsAsync(HomePortDb db, TimeProvider time, ILogger logger, CancellationToken cancellationToken)
    {
        // NOCASE, like the column: any case, and any spaces around it.
        var users = await db.Users
            .Where(u => u.Email != null && EF.Functions.Collate(u.Email.Trim(), "NOCASE") == User.GuestEmail)
            .ToListAsync(cancellationToken);
        if (users.Count == 0)
        {
            return 0;
        }

        var now = time.GetUtcNow().UtcDateTime;
        foreach (var user in users)
        {
            user.Email = null;
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                Action = "user.update",
                Detail = $"user {user.Id} ({user.Username}): email {User.GuestEmail} cleared at startup; it is reserved for forward auth's guest",
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        LogClearedReservedEmails(logger, users.Count);
        return users.Count;
    }

    [LoggerMessage(EventId = 102, Level = LogLevel.Warning, Message = "Cleared the reserved guest email from {Count} account(s); see the audit log")]
    private static partial void LogClearedReservedEmails(ILogger logger, int count);
}
