namespace HomePort.Web.AdminApi;

/// <summary>Writes a file only the app's own user can read (mode 600 on Linux), for a token handed over through a file.</summary>
internal static class PrivateFile
{
    public static void Write(string path, string text)
    {
        // A file left from before may have looser permissions; start over so the new one is created 600.
        File.Delete(path);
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
