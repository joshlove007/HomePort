using System.Globalization;
using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Hosting;

/// <summary>What starts HomePort again after it stops, as far as it can tell from the inside.</summary>
internal enum StartedAgainBy
{
    /// <summary>Kubernetes always starts it again.</summary>
    Kubernetes,

    /// <summary>A container: only with a restart policy, which can't be seen from inside it.</summary>
    Container,

    /// <summary>A systemd service: only with <c>Restart=always</c>, which it can't see either.</summary>
    Service,

    /// <summary>Started by hand, or by something it doesn't know: probably nothing does.</summary>
    Nobody,
}

/// <summary>
/// "Restart HomePort now" on the admin pages (<c>RestartHomePort.razor</c>). HomePort can only stop itself, cleanly, like
/// <c>docker stop</c> does; whatever runs it starts it again. It never talks to Docker.
/// </summary>
internal sealed class AppRestart(IHostApplicationLifetime lifetime)
{
    public const string AuditAction = "system.restart";

    /// <summary>
    /// On <c>/healthz/ready</c>: which process answers. The waiting page (js/restart.js) reads it, so it never takes the old
    /// process, still stopping, for the new one. Random, so it says nothing else to a stranger.
    /// </summary>
    public const string InstanceHeader = "X-HomePort-Instance";

    private int _asked;

    /// <summary>Somebody was allowed to restart HomePort, so it stops any moment now.</summary>
    public bool Asked => Volatile.Read(ref _asked) == 1;

    public string Instance { get; } = RandomNumberGenerator.GetHexString(16, lowercase: true);

    public static StartedAgainBy Keeper { get; } = Detect(Environment.GetEnvironmentVariable, Environment.ProcessId);

    internal static StartedAgainBy Detect(Func<string, string?> variable, int processId) =>
        !string.IsNullOrEmpty(variable("KUBERNETES_SERVICE_HOST")) ? StartedAgainBy.Kubernetes
        : string.Equals(variable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase) ? StartedAgainBy.Container
        // systemd sets it to the service's own process; a program started from a service only inherits it.
        : variable("SYSTEMD_EXEC_PID") == processId.ToString(CultureInfo.InvariantCulture) ? StartedAgainBy.Service
        : StartedAgainBy.Nobody;

    /// <summary>
    /// Whether <paramref name="caller"/> may restart HomePort now, audited. Null means <see cref="Stop"/> may follow. A
    /// second click, or a second Admin, gets null too, without a second entry: they wait for the same restart.
    /// <paramref name="restore"/> is the staged restore they were told about (<see cref="PendingRestore.KeyOf"/>), null for
    /// none; <see cref="BackupsAdmin.StagedChanged"/> when it's another by now. After a yes, nothing can be staged any more.
    /// </summary>
    public async Task<AdminError?> AskAsync(IServiceProvider services, CurrentUser caller, string? restore, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        if (caller.IsScopedToken ||
            await AdminPage.ResolveCallerAsync(db, caller, time.GetUtcNow().UtcDateTime, cancellationToken) is not { GroupId: GroupLevels.Admin } admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only Admins can restart HomePort. If your session ended, sign in again.");
        }

        await BackupsAdmin.Staging.WaitAsync(cancellationToken);
        try
        {
            if (PendingRestore.KeyOf(PendingRestore.Waiting(services.GetRequiredService<HomePortOptions>().ResolvedDataPath)) != restore)
            {
                return BackupsAdmin.StagedChanged;
            }

            if (Interlocked.CompareExchange(ref _asked, 1, 0) != 0)
            {
                return null;
            }
        }
        finally
        {
            BackupsAdmin.Staging.Release();
        }

        try
        {
            AdminAudit.Add(db, admin, time, AuditAction, "With the button on the admin page");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch
        {
            Volatile.Write(ref _asked, 0);
            throw;
        }
    }

    /// <summary>Stops HomePort, once somebody was allowed to. In the background: stopping also ends the page that asked.</summary>
    public void Stop()
    {
        if (Asked)
        {
            _ = Task.Run(lifetime.StopApplication);
        }
    }
}
