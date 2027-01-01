using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>
/// Sessions that started while the server's clock ran ahead, before it was put right. Nothing can be said to have happened
/// since they began, so HomePort refuses and ends them.
/// </summary>
public static class AheadSessions
{
    /// <summary>A few minutes ahead are only the clock being set.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromMinutes(5);

    /// <summary>Ends them, only those that signed in with <paramref name="method"/> when it's given. Returns how many ended.</summary>
    public static async Task<int> EndAsync(HomePortDb db, DateTime now, string? method, CancellationToken cancellationToken)
    {
        var upTo = now + Slack;
        var ahead = db.Sessions.Where(s => !s.Revoked && s.Created > upTo);
        if (method is not null)
        {
            ahead = ahead.Where(s => s.Method == method);
        }

        // Looks first: a write waits for the database.
        if (!await ahead.AnyAsync(cancellationToken))
        {
            return 0;
        }

        var ended = await ahead.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        db.AccessChanged();
        return ended;
    }
}
