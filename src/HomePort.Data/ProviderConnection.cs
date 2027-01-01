using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>The time a single sign-on provider's connection (its address, tenant or client) changed.</summary>
public static class ProviderConnection
{
    /// <summary>
    /// The time to note for a change to the provider in <paramref name="section"/> (<c>oidc.&lt;id&gt;</c>) at <paramref name="now"/>, for
    /// whoever saves it, in the save's own transaction. Never before the newest session from that provider: the clock may have been
    /// set back since, and every session there is now came from the connection before. Any other section just gets <paramref name="now"/>.
    /// </summary>
    public static async Task<DateTime> ChangedAtAsync(HomePortDb db, string section, DateTime now, CancellationToken cancellationToken)
    {
        if (!section.StartsWith("oidc.", StringComparison.Ordinal))
        {
            return now;
        }

        // As Session.Method names it.
        var method = $"oidc:{section["oidc.".Length..]}";
        return await db.Sessions.Where(s => s.Method == method).MaxAsync(s => (DateTime?)s.Created, cancellationToken) is { } newest && newest > now ? newest : now;
    }
}
