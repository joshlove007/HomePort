using System.Collections.Concurrent;

namespace HomePort.Web.Plugins;

/// <summary>
/// When each background scheduler last went round its loop (in memory, so a restart starts empty), for
/// <c>GET /api/v2/test/cron</c>. A scheduler counts as running while its last round is younger than its
/// <see cref="StaleAfter"/>, which leaves room for a long run in between.
/// </summary>
internal sealed class SchedulerHeartbeat
{
    /// <summary><see cref="PluginScheduler"/>: HealthChecks, ShuckStop and the chat retention.</summary>
    public const string Plugins = "plugins";

    /// <summary><see cref="Users.Avatars.AvatarRefreshService"/>: the directory photo refresh and the avatar file sweep.</summary>
    public const string Avatars = "avatars";

    public static readonly IReadOnlyDictionary<string, TimeSpan> StaleAfter = new Dictionary<string, TimeSpan>
    {
        [Plugins] = TimeSpan.FromMinutes(10),
        [Avatars] = TimeSpan.FromMinutes(30),
    };

    private readonly ConcurrentDictionary<string, DateTimeOffset> _beats = new();

    public void Beat(string scheduler, DateTimeOffset now) => _beats[scheduler] = now;

    public DateTimeOffset? Last(string scheduler) => _beats.TryGetValue(scheduler, out var at) ? at : null;

    public bool IsRunning(string scheduler, DateTimeOffset now) => Last(scheduler) is { } at && now - at < StaleAfter[scheduler];
}
