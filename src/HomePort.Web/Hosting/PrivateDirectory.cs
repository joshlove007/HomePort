namespace HomePort.Web.Hosting;

internal static class PrivateDirectory
{
    /// <summary>
    /// Creates (or tightens) a directory that only the app's own user can open (mode 700 on Linux). Key files inside
    /// inherit that protection whatever mode they are written with.
    /// </summary>
    internal static DirectoryInfo Ensure(string path)
    {
        var directory = Directory.Exists(path)
            ? new DirectoryInfo(path)
            : OperatingSystem.IsWindows()
                ? Directory.CreateDirectory(path)
                : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        if (!OperatingSystem.IsWindows())
        {
            directory.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }

        return directory;
    }
}
