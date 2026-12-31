using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HomePort.Data;

/// <summary>
/// Opens a file <see cref="SecretFileRule"/> let through and looks at what was really opened, since anything on the way
/// can change between looking and opening: only a regular file, and only the one at that exact path.
/// </summary>
internal static class SecretFileHandle
{
    /// <summary>
    /// <paramref name="path"/> (a real path, without links) opened for reading, or null when something else is there by
    /// now. Never waits: opening a named pipe the usual way would, until somebody writes to it.
    /// </summary>
    /// <exception cref="IOException">It can't be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">HomePort may not read it.</exception>
    public static SafeFileHandle? Open(string path)
    {
        var handle = OperatingSystem.IsLinux() ? OpenOnLinux(path) : File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (handle.Type == FileHandleType.RegularFile && IsAt(handle, path))
            {
                return handle;
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        handle.Dispose();
        return null;
    }

    private static bool IsAt(SafeFileHandle handle, string path) =>
        OperatingSystem.IsLinux() ? string.Equals(new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget, path, StringComparison.Ordinal)
        : !OperatingSystem.IsWindows() || string.Equals(FinalPath(handle), path, StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("linux")]
    private static SafeFileHandle OpenOnLinux(string path)
    {
        // Linux numbers O_NOFOLLOW differently on ARM; the other two are the same on every platform .NET runs on.
        const int NonBlocking = 0x800, CloseOnExec = 0x80000;
        var noFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 0x8000 : 0x20000;
        var name = Encoding.UTF8.GetBytes(path + '\0');
        while (true)
        {
            var descriptor = LinuxOpen(name, NonBlocking | CloseOnExec | noFollow);
            if (descriptor >= 0)
            {
                return new SafeFileHandle(descriptor, ownsHandle: true);
            }

            const int Interrupted = 4, NotPermitted = 1, NoAccess = 13;
            switch (Marshal.GetLastPInvokeError())
            {
                case Interrupted:
                    continue;
                case NotPermitted or NoAccess:
                    throw new UnauthorizedAccessException("The file can't be read.");
                case var error:
                    throw new IOException($"The file can't be opened (error {error}).");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? FinalPath(SafeFileHandle handle)
    {
        const string Prefix = @"\\?\";
        var buffer = new char[32 * 1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
        {
            return null;
        }

        var path = new string(buffer, 0, (int)length);
        return path.StartsWith(Prefix, StringComparison.Ordinal) ? path[Prefix.Length..] : path;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int LinuxOpen(byte[] path, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint size, uint flags);
}
