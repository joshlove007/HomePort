using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>The time a single sign-on provider's connection (its address, tenant or client) changed.</summary>
public static class ProviderConnection
{
    // The same as ClockAhead.Slack in HomePort.Web: a session further ahead is refused and ended, so it names nobody, and
    // a clock that was years ahead once doesn't keep everybody out until then.
    private static readonly TimeSpan Slack = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The time to note for a change to the provider in <paramref name="section"/> (<c>oidc.&lt;id&gt;</c>) at <paramref name="now"/>, for
    /// whoever saves it, in the save's own transaction. Never before the newest session from that provider: the clock may have been
    /// set back since, and every session in use now came from the connection before. Any other section just gets <paramref name="now"/>.
    /// </summary>
    public static async Task<DateTime> ChangedAtAsync(HomePortDb db, string section, DateTime now, CancellationToken cancellationToken)
    {
        if (!section.StartsWith("oidc.", StringComparison.Ordinal))
        {
            return now;
        }

        // As Session.Method names it.
        var method = $"oidc:{section["oidc.".Length..]}";
        var upTo = now + Slack;
        return await db.Sessions.Where(s => s.Method == method && !s.Revoked && s.Created <= upTo).MaxAsync(s => (DateTime?)s.Created, cancellationToken) is { } newest && newest > now ? newest : now;
    }
}
