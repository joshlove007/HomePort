using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>The time a single sign-on provider's connection (its address, tenant or client) changed.</summary>
public static class ProviderConnection
{
    public const string EndedAction = "session.clock-ahead";

    /// <summary>
    /// The time to note for a change to the provider in <paramref name="section"/> (<c>oidc.&lt;id&gt;</c>) at <paramref name="now"/>, for
    /// whoever saves it, in the save's own transaction. Never before the newest session from that provider: the clock may have been
    /// set back since, and every session there is now came from the connection before. Any other section just gets <paramref name="now"/>.
    /// Ends that provider's <see cref="AheadSessions"/> first, so a clock that was years ahead once doesn't keep everybody out until then.
    /// </summary>
    public static async Task<DateTime> ChangedAtAsync(HomePortDb db, string section, DateTime now, CancellationToken cancellationToken)
    {
        if (!section.StartsWith("oidc.", StringComparison.Ordinal))
        {
            return now;
        }

        // As Session.Method names it.
        var provider = section["oidc.".Length..];
        var method = $"oidc:{provider}";
        if (await AheadSessions.EndAsync(db, now, method, cancellationToken) is > 0 and var ended)
        {
            db.AuditLog.Add(new AuditEntry { Time = now, Action = EndedAction, Detail = $"{ended} session(s) from {provider} ended: they started while the server's clock was ahead" });
        }

        return await db.Sessions.Where(s => s.Method == method && !s.Revoked).MaxAsync(s => (DateTime?)s.Created, cancellationToken) is { } newest && newest > now ? newest : now;
    }
}
