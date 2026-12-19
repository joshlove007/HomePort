using System.Collections.Concurrent;

namespace HomePort.Web.Plugins;

/// <summary>
/// When each background scheduler last showed it was alive (in memory, so a restart starts empty), for
/// <c>GET /api/v2/test/cron</c>. A scheduler beats every round of its loop and, through <see cref="WhileAsync"/>, every
/// <see cref="BeatInterval"/> while a run is in progress, so a long run (a 100-service HealthChecks run takes minutes)
/// still counts as running. It counts as stopped once its last beat is older than its <see cref="StaleAfter"/>.
/// </summary>
internal sealed class SchedulerHeartbeat
{
    /// <summary><see cref="PluginScheduler"/>: HealthChecks, ShuckStop and the chat retention.</summary>
    public const string Plugins = "plugins";

    /// <summary><see cref="Users.Avatars.AvatarRefreshService"/>: the directory photo refresh and the avatar file sweep.</summary>
    public const string Avatars = "avatars";

    public static readonly TimeSpan BeatInterval = TimeSpan.FromMinutes(1);

    /// <summary>A few of the scheduler's own waits (30 seconds, 5 minutes) and <see cref="BeatInterval"/>s.</summary>
    public static readonly IReadOnlyDictionary<string, TimeSpan> StaleAfter = new Dictionary<string, TimeSpan>
    {
        [Plugins] = TimeSpan.FromMinutes(5),
        [Avatars] = TimeSpan.FromMinutes(15),
    };

    private readonly ConcurrentDictionary<string, DateTimeOffset> _beats = new();

    public void Beat(string scheduler, DateTimeOffset now) => _beats[scheduler] = now;

    public DateTimeOffset? Last(string scheduler) => _beats.TryGetValue(scheduler, out var at) ? at : null;

    public bool IsRunning(string scheduler, DateTimeOffset now) => Last(scheduler) is { } at && now - at < StaleAfter[scheduler];

    /// <summary>Runs <paramref name="work"/>, beating now and every <see cref="BeatInterval"/> until it ends (however it ends).</summary>
    public async Task WhileAsync(string scheduler, TimeProvider time, Func<Task> work)
    {
        Beat(scheduler, time.GetUtcNow());
        using var timer = new PeriodicTimer(BeatInterval, time);
        var running = work();
        while (await Task.WhenAny(running, timer.WaitForNextTickAsync().AsTask()) != running)
        {
            Beat(scheduler, time.GetUtcNow());
        }

        await running;
    }
}
