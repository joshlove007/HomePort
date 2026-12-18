using System.Diagnostics;
using System.Globalization;

namespace HomePort.Parity;

/// <summary>
/// Who started a parity container, stored in its <see cref="Docker.OwnerLabel"/> as
/// <c>&lt;machine&gt;|&lt;boot time&gt;|&lt;pid&gt;|&lt;process start time&gt;</c> (times in unix seconds). The orphan sweep only
/// touches containers started on this host (same machine name and boot) by a process that no longer runs; a Docker
/// engine shared with other machines or users keeps theirs.
/// </summary>
public sealed record ContainerOwner(string Host, long BootTime, int ProcessId, long StartTime)
{
    /// <summary>The boot time is derived from the uptime counter, so it wobbles by a little; a reboot moves it by far more.</summary>
    private const long BootTolerance = 60;

    public static ContainerOwner Current
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return new ContainerOwner(Environment.MachineName, CurrentBootTime, self.Id, StartTimeOf(self));
        }
    }

    private static long CurrentBootTime => DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (Environment.TickCount64 / 1000);

    /// <summary>Null for a label this harness didn't write.</summary>
    public static ContainerOwner? Parse(string label)
    {
        var parts = label.Split('|');
        return parts.Length == 4
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var boot)
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            && parts[0].Length > 0
                ? new ContainerOwner(parts[0], boot, pid, start)
                : null;
    }

    public bool IsThisHost => Host == Environment.MachineName && Math.Abs(BootTime - CurrentBootTime) <= BootTolerance;

    /// <summary>
    /// Whether the owning process still runs: same id and same start time, so a reused id doesn't count. A process whose
    /// start time can't be read counts as running, so the sweep never removes something it isn't sure of.
    /// </summary>
    public bool IsRunning
    {
        get
        {
            try
            {
                using var process = Process.GetProcessById(ProcessId);
                return !process.HasExited && StartTimeOf(process) == StartTime;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return true;
            }
        }
    }

    public override string ToString() =>
        string.Join('|', Host, BootTime.ToString(CultureInfo.InvariantCulture), ProcessId.ToString(CultureInfo.InvariantCulture), StartTime.ToString(CultureInfo.InvariantCulture));

    private static long StartTimeOf(Process process) => new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeSeconds();
}
