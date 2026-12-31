using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace HomePort.Web.Https;

/// <summary>
/// Ports below 1024 without root (docs/https.md "Ports 443 and 80 without root"). The image has a second copy of the
/// <c>dotnet</c> starter that may have the right <c>CAP_NET_BIND_SERVICE</c>, if the container gives it. It only lies ready
/// then: this turns it on for the moment a port is opened and off again. So a container that doesn't give it still starts, and
/// HomePort can say what's missing.
/// </summary>
internal static class LowPorts
{
    private const int BindService = 10;
    private const uint Version3 = 0x20080522;
    private const int FirstFreePort = 1024;

    /// <summary>Whether this process is allowed to open <paramref name="port"/>. True when that can't be found out.</summary>
    public static bool MayOpen(int port)
    {
        if (!OperatingSystem.IsLinux())
        {
            return true;
        }

        try
        {
            const string setting = "/proc/sys/net/ipv4/ip_unprivileged_port_start";
            return MayOpen(port, File.Exists(setting) ? File.ReadAllText(setting) : null, File.ReadAllLines("/proc/self/status"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <param name="port">The port to open.</param>
    /// <param name="firstFree">Linux's first port that needs no right; null before 4.11, which has no such setting.</param>
    /// <param name="status">The lines of <c>/proc/self/status</c>.</param>
    internal static bool MayOpen(int port, string? firstFree, IEnumerable<string> status)
    {
        if (port >= (int.TryParse(firstFree, NumberStyles.Integer, CultureInfo.InvariantCulture, out var first) ? first : FirstFreePort))
        {
            return true;
        }

        return status.FirstOrDefault(line => line.StartsWith("CapPrm:", StringComparison.Ordinal)) is not { } line ||
               !ulong.TryParse(line.AsSpan("CapPrm:".Length).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rights) ||
               (rights & (1UL << BindService)) != 0;
    }

    /// <summary>Opens a port for Kestrel. Rights belong to a thread in Linux, and all of this happens on one.</summary>
    public static Socket Listen(EndPoint endpoint)
    {
        var raised = OperatingSystem.IsLinux() && endpoint is IPEndPoint { Port: > 0 and < FirstFreePort } && Raise(true);
        try
        {
            return SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
        }
        finally
        {
            if (raised)
            {
                Raise(false);
            }
        }
    }

    // True when it changed something: a process that has the right all the time, such as root's, keeps it.
    private static bool Raise(bool on)
    {
        var header = new Header { Version = Version3 };
        var rights = new Rights[2];
        const uint bit = 1U << BindService;
        try
        {
            if (capget(ref header, rights) != 0 || (rights[0].Permitted & bit) == 0 || ((rights[0].Effective & bit) != 0) == on)
            {
                return false;
            }

            rights[0].Effective ^= bit;
            return capset(ref header, rights) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // Opening the port then works or fails as it would without this.
            return false;
        }
    }

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int capget(ref Header header, [In, Out] Rights[] rights);

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int capset(ref Header header, [In] Rights[] rights);

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Version;

        /// <summary>0: this thread.</summary>
        public int Thread;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rights
    {
        public uint Effective;
        public uint Permitted;
        public uint Inheritable;
    }
}
