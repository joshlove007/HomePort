namespace HomePort.Web.AdminApi;

/// <summary>Writes a file only the app's own user can read (mode 600 on Linux), for a token handed over through a file.</summary>
internal static class PrivateFile
{
    /// <param name="replace">
    /// Delete a file already there first (HomePort's own setup-token file, which may have looser permissions). Without
    /// it an existing file is never touched, and <see cref="IOException"/> says so.
    /// </param>
    public static void Write(string path, string text, bool replace = false)
    {
        if (replace)
        {
            File.Delete(path);
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }
}
