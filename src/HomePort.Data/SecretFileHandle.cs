using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace HomePort.Data;

/// <summary>
/// Opens a file <see cref="SecretFileRule"/> let through and looks at what was really opened, since anything on the way
/// can change between looking and opening: only a regular file, and only the one at that exact path.
/// </summary>
internal static class SecretFileHandle
{
    // The one open under way for each path. An open can block for good (a named pipe nobody writes to) and .NET can't
    // stop it, so the next read of that path waits for the same one instead of leaving another thread behind.
    private static readonly ConcurrentDictionary<string, Task<SafeFileHandle>> Opening = new(StringComparer.Ordinal);

    /// <summary><paramref name="path"/> (a real path, without links) opened for reading, or null when something else is there by now.</summary>
    /// <exception cref="TimeoutException">It didn't open within <paramref name="limit"/>.</exception>
    public static async Task<SafeFileHandle?> OpenAsync(string path, TimeSpan limit, CancellationToken cancellationToken)
    {
        var handle = await OpenInTimeAsync(path, limit, cancellationToken);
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

    private static async Task<SafeFileHandle> OpenInTimeAsync(string path, TimeSpan limit, CancellationToken cancellationToken)
    {
        var started = TimeProvider.System.GetTimestamp();
        TimeSpan Left() => limit - TimeProvider.System.GetElapsedTime(started) is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

        var mine = new Task<SafeFileHandle>(() => File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read), CancellationToken.None, TaskCreationOptions.LongRunning);
        while (Opening.GetOrAdd(path, mine) is var other && other != mine)
        {
            // Only whether it's done matters: that handle belongs to whoever opened it.
            await Task.WhenAny(other).WaitAsync(Left(), cancellationToken);
            Opening.TryRemove(KeyValuePair.Create(path, other));
        }

        mine.Start(TaskScheduler.Default);
        try
        {
            return await mine.WaitAsync(Left(), cancellationToken);
        }
        catch
        {
            // Nobody waits for it any more: close it if it still opens.
            _ = mine.ContinueWith(late =>
            {
                Opening.TryRemove(KeyValuePair.Create(path, mine));
                if (late.IsCompletedSuccessfully)
                {
                    late.Result.Dispose();
                }

                _ = late.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
        finally
        {
            if (mine.IsCompleted)
            {
                Opening.TryRemove(KeyValuePair.Create(path, mine));
            }
        }
    }

    // Where the system can't say what was opened, nothing is read.
    private static bool IsAt(SafeFileHandle handle, string path) =>
        OperatingSystem.IsLinux() ? string.Equals(new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget, path, StringComparison.Ordinal)
        : OperatingSystem.IsWindows() && string.Equals(FinalPath(handle), path, StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    private static string? FinalPath(SafeFileHandle handle)
    {
        // A network path (\\?\UNC\server\share) stays UNC\..., which is never the path of one of ours.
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint size, uint flags);
}
