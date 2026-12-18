using System.Collections.Concurrent;
using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Tabs;

/// <summary>
/// What every frame check goes through, from the endpoint and from the tab editor alike: at most
/// <see cref="ChecksPerMinute"/> per person in any minute, then the check (<see cref="FrameCheck"/>), then an audit
/// entry naming the caller, the host and port (never the path or query, which can carry tokens) and the verdict.
/// </summary>
internal sealed class FrameCheckGate(TimeProvider time)
{
    public const int ChecksPerMinute = 6;

    public const string LimitMessage = "That's a lot of checks in a short time. Try again in a minute.";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<int, Queue<DateTime>> _recent = new();

    /// <summary>The check's result, or null when the caller already used up this minute's checks.</summary>
    public static async Task<FrameCheckResult?> RunAsync(IServiceProvider services, CurrentUser caller, string? url, Uri portal, CancellationToken cancellationToken)
    {
        if (!services.GetRequiredService<FrameCheckGate>().TryStart(caller.Id ?? 0))
        {
            return null;
        }

        var result = await services.GetRequiredService<FrameCheck>().CheckAsync(url, portal, cancellationToken);
        var target = FrameCheck.IsCheckableUrl(url, out var uri)
            ? $"{uri.IdnHost}:{uri.Port.ToString(CultureInfo.InvariantCulture)}"
            : "an address that isn't http(s)";
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "tab.framecheck",
            $"Frame check of {target}: {result.Verdict.ToString().ToLowerInvariant()}");
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    /// <summary>Counts a check for <paramref name="userId"/>; false when they already had their share this minute.</summary>
    internal bool TryStart(int userId)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var recent = _recent.GetOrAdd(userId, _ => new Queue<DateTime>());
        lock (recent)
        {
            while (recent.TryPeek(out var oldest) && now - oldest >= Window)
            {
                recent.Dequeue();
            }

            if (recent.Count >= ChecksPerMinute)
            {
                return false;
            }

            recent.Enqueue(now);
            return true;
        }
    }
}
