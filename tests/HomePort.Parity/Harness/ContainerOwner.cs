using System.Diagnostics;
using System.Globalization;

namespace HomePort.Parity;

/// <summary>
/// Who started a parity container, stored in its <see cref="Docker.OwnerLabel"/> as
/// <c>&lt;machine&gt;|&lt;boot&gt;|&lt;pid&gt;|&lt;process start time&gt;</c>. The orphan sweep only touches containers started on
/// this host (same machine name and boot) by a process that no longer runs; a Docker engine shared with other machines or
/// users keeps theirs.
/// </summary>
/// <param name="Boot">
/// The boot identity: on Linux <c>boot_id:pid namespace</c> (two containers or hosts can share a kernel boot but not a
/// PID namespace, and process ids only mean something inside one), on macOS <c>kern.boottime</c> seconds (both compared
/// exactly), or on Windows
/// the boot time in unix seconds derived from the uptime counter (compared within a minute, since it wobbles).
/// </param>
public sealed record ContainerOwner(string Host, string Boot, int ProcessId, long StartTime)
{
    private const long WindowsBootTolerance = 60;

    private static readonly Lazy<string?> CurrentBoot = new(ReadBoot);

    public static ContainerOwner Current
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return new ContainerOwner(Environment.MachineName, CurrentBoot.Value ?? "", self.Id, StartTimeOf(self));
        }
    }

    /// <summary>Null for a label this harness didn't write, or one written where the boot couldn't be read.</summary>
    public static ContainerOwner? Parse(string label)
    {
        var parts = label.Split('|');
        return parts.Length == 4
            && parts[0].Length > 0
            && parts[1].Length > 0
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
                ? new ContainerOwner(parts[0], parts[1], pid, start)
                : null;
    }

    /// <summary>Same machine and same boot. False when this host's boot can't be read, so nothing is swept then.</summary>
    public bool IsThisHost =>
        Host == Environment.MachineName && CurrentBoot.Value is { } boot && SameBoot(Boot, boot, tolerant: OperatingSystem.IsWindows());

    internal static bool SameBoot(string labelled, string current, bool tolerant) =>
        tolerant
            ? long.TryParse(labelled, NumberStyles.None, CultureInfo.InvariantCulture, out var a)
              && long.TryParse(current, NumberStyles.None, CultureInfo.InvariantCulture, out var b)
              && Math.Abs(a - b) <= WindowsBootTolerance
            : labelled == current;

    /// <summary><c>&lt;boot_id&gt;:&lt;pid namespace link&gt;</c> (for example <c>pid:[4026531836]</c>); null when either is missing.</summary>
    internal static string? LinuxBoot(string? bootId, string? pidNamespace) =>
        string.IsNullOrEmpty(bootId) || string.IsNullOrEmpty(pidNamespace) ? null : $"{bootId}:{pidNamespace}";

    /// <summary>The seconds of <c>sysctl -n kern.boottime</c> output such as <c>{ sec = 1765432100, usec = 5 } Thu Dec ...</c>.</summary>
    internal static string? ParseMacBootTime(string output)
    {
        var match = System.Text.RegularExpressions.Regex.Match(output, @"\bsec\s*=\s*(\d+)");
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ReadBoot()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return LinuxBoot(
                    File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(),
                    new FileInfo("/proc/self/ns/pid").LinkTarget);
            }

            if (OperatingSystem.IsMacOS())
            {
                using var sysctl = Process.Start(new ProcessStartInfo("sysctl", "-n kern.boottime") { RedirectStandardOutput = true, UseShellExecute = false });
                var output = sysctl?.StandardOutput.ReadToEnd() ?? "";
                sysctl?.WaitForExit();
                return ParseMacBootTime(output);
            }

            // Windows: GetTickCount64 keeps counting through sleep, so now minus uptime is the boot time.
            return (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (Environment.TickCount64 / 1000)).ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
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
        string.Join('|', Host, Boot, ProcessId.ToString(CultureInfo.InvariantCulture), StartTime.ToString(CultureInfo.InvariantCulture));

    private static long StartTimeOf(Process process) => new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeSeconds();
}
