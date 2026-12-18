namespace HomePort.Import;

/// <summary>
/// Folders for the importer's temporary copies (the database snapshot), which hold users' hashes and secrets: only the
/// app's own user can open them (mode 700 on Linux), the same rule HomePort.Web's PrivateDirectory applies to the keys.
/// </summary>
internal static class OwnerOnlyDirectory
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Creates <paramref name="path"/> (or tightens it if it exists) and returns its full path.</summary>
    public static string Create(string path)
    {
        var directory = Directory.Exists(path)
            ? new DirectoryInfo(path)
            : OperatingSystem.IsWindows() ? Directory.CreateDirectory(path) : Directory.CreateDirectory(path, OwnerOnly);

        if (!OperatingSystem.IsWindows())
        {
            directory.UnixFileMode = OwnerOnly;
        }

        return directory.FullName;
    }

    /// <summary>Deletes the folder and everything in it; a failure (a file still open) is ignored.</summary>
    public static void Delete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
