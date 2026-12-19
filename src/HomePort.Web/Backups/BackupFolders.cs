using HomePort.Web.Hosting;

namespace HomePort.Web.Backups;

/// <summary>
/// Where backup and restore work happens in the data folder, all owner-only (mode 700 on Linux):
/// <c>backup-work/</c> for exports waiting to be downloaded and uploaded archives being checked,
/// <c>restore-pending/</c> for a restore staged for the next start, and <c>restore-previous/</c> for the files a restore
/// replaced.
/// </summary>
internal static class BackupFolders
{
    public const string WorkFolderName = "backup-work";
    public const string PendingFolderName = "restore-pending";
    public const string PreviousFolderName = "restore-previous";

    public static string Work(string dataPath) => PrivateDirectory.Ensure(Path.Combine(dataPath, WorkFolderName)).FullName;

    /// <summary>A new file only the app's own user can read, created empty before anything is written to it.</summary>
    public static FileStream CreatePrivate(string path)
    {
        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, create);
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
