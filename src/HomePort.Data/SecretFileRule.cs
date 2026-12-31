using System.Text;

namespace HomePort.Data;

/// <summary>
/// Which files a setting may name with <c>file:</c> (<see cref="SecretStore.ResolveAsync"/>): regular files in one
/// folder, <c>/run/secrets</c> (where Docker puts its secrets) unless whoever runs the server names another one with
/// <c>HomePort__SecretFileFolder</c>, and never anything in HomePort's own data folder. The same rule holds when a
/// setting is saved and each time the file is read.
/// <para>
/// A path outside the folder is refused by its text alone, before anything looks at the disk. Inside it links are
/// followed one step at a time and must stay inside: that's how Kubernetes lays out a mounted secret.
/// </para>
/// </summary>
public sealed class SecretFileRule
{
    public const string DefaultFolder = "/run/secrets";

    /// <summary>The largest secret file read.</summary>
    public const int MaxBytes = 64 * 1024;

    private const int MaxLinks = 40;

    // A file opens at once; only something else (a named pipe) keeps it waiting.
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(5);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string _folder;
    private readonly string _dataPath;

    /// <param name="folder">
    /// The allowed folder; <see cref="DefaultFolder"/> when null, empty or too wide (<see cref="FolderProblem"/>). Never
    /// throws for one it can't use: a wrong setting mustn't keep HomePort from starting.
    /// </param>
    /// <param name="dataPath">HomePort's data folder, never readable this way whatever the allowed folder is.</param>
    public SecretFileRule(string? folder, string dataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataPath);
        _dataPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataPath));
        Folder = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder.Trim();
        if (WhyUnusable(Folder, _dataPath) is { } why && Folder != DefaultFolder)
        {
            FolderProblem = $"HomePort__SecretFileFolder is {Folder}, which {why}. HomePort ignores it and only reads secret files in {DefaultFolder}.";
            Folder = DefaultFolder;
        }

        _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
    }

    /// <summary>The allowed folder in use, for messages.</summary>
    public string Folder { get; }

    /// <summary>Why the folder whoever runs the server named is ignored, for the log and the pages, or null.</summary>
    public string? FolderProblem { get; }

    /// <summary>
    /// Why <paramref name="reference"/> (a whole setting value, <c>file:</c> included) is refused, as a sentence for the
    /// page, or null. Empty is fine: no file. A file that isn't there is fine too, it may be mounted later.
    /// </summary>
    public string? Problem(string? reference)
    {
        var trimmed = reference?.Trim() ?? string.Empty;
        return trimmed.Length == 0 ? null : Find(trimmed).Problem;
    }

    /// <summary><see cref="Problem"/> for a form: a reference that's already <paramref name="saved"/> doesn't stop other changes from being saved, since reading it is refused anyway.</summary>
    public string? ProblemWithChange(string? saved, string? submitted) =>
        string.Equals(saved?.Trim() ?? string.Empty, submitted?.Trim() ?? string.Empty, StringComparison.Ordinal) ? null : Problem(submitted);

    /// <summary>When the file <paramref name="reference"/> names was last written (UTC), or null when it's refused or not there.</summary>
    public DateTime? LastWritten(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        try
        {
            return Find(reference.Trim()).Path is { } path && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The real file behind <paramref name="reference"/>, with every link followed, or why it's refused. Neither when
    /// nothing is there.
    /// </summary>
    internal (string? Path, string? Problem) Find(string reference)
    {
        if (!reference.StartsWith(SecretStore.FileReferencePrefix, StringComparison.Ordinal) ||
            FullPath(reference[SecretStore.FileReferencePrefix.Length..]) is not { } path)
        {
            return (null, $"A secret file must look like {SecretStore.FileReferencePrefix}{Folder.TrimEnd('/', '\\')}/name.");
        }

        if (IsInside(path, _dataPath))
        {
            return (null, DataFolderProblem);
        }

        if (!IsInside(path, _folder) || path.Length == _folder.Length)
        {
            return (null, OutsideProblem);
        }

        try
        {
            return Follow(Path.GetRelativePath(_folder, path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not there (yet), or a folder HomePort may not look into.
            return (null, null);
        }
    }

    /// <summary>The text of the file <see cref="Find"/> returned, or null when it isn't a regular file with 1 to <see cref="MaxBytes"/> bytes.</summary>
    internal static async Task<string?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        // Pipes and devices have no length: they aren't opened, since that could wait forever. What was opened is looked at
        // again, in case it changed in between.
        if (new FileInfo(path).Length is 0 or > MaxBytes)
        {
            return null;
        }

        using var handle = await SecretFileHandle.OpenAsync(path, OpenLimit, cancellationToken);
        if (handle is null || RandomAccess.GetLength(handle) is 0 or > MaxBytes)
        {
            return null;
        }

        await using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 0);
        // One more than allowed, to notice a file that grew since.
        var buffer = new byte[MaxBytes + 1];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        if (read > MaxBytes)
        {
            return null;
        }

        using var reader = new StreamReader(new MemoryStream(buffer, 0, read), Encoding.UTF8);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static string? WhyUnusable(string folder, string dataPath)
    {
        if (FullPath(folder) is not { } full)
        {
            return "isn't a plain absolute path";
        }

        try
        {
            var (real, data) = (RealFolder(full), RealFolder(dataPath));
            return Path.GetPathRoot(real) == real ? "is a whole disk"
                : IsInside(data, real) ? "contains HomePort's own data folder"
                : IsInside(real, data) ? "is in HomePort's own data folder"
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "HomePort can't look into";
        }
    }

    private string OutsideProblem =>
        $"HomePort only reads secret files in {Folder}. Put the file there, or have whoever runs the server name another folder with HomePort__SecretFileFolder.";

    private string LinkProblem => $"That file is a link that leads out of {Folder}. HomePort only reads secret files in that folder.";

    private string DataFolderProblem => $"HomePort doesn't read secret files from its own data folder. Put the file in {Folder}.";

    // The path as the system would open it, or null when it isn't a plain absolute path. Decided on the text: on Windows
    // even GetFullPath can look at the disk, so network (\\server\share, //server/share) and device paths (\\?\, \\.\)
    // never get that far.
    private static string? FullPath(string path)
    {
        if (path.Length == 0 || path.Any(char.IsControl) || (path.Length > 1 && IsSeparator(path[0]) && IsSeparator(path[1])) ||
            path.Split('/', '\\').Contains(".."))
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            // C:\folder\name, or /folder/name on the current drive. Not C:name, \??\ or a name:stream.
            var hasDrive = path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsSeparator(path[2]);
            if ((!hasDrive && !IsSeparator(path[0])) || path.AsSpan(hasDrive ? 2 : 0).IndexOfAny(':', '?', '*') >= 0)
            {
                return null;
            }
        }
        else if (path[0] != '/')
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    // Walks from the allowed folder to the file. A step is only looked at once it's known to be inside, so a link that
    // leads out is refused without touching what it points at.
    private (string? Path, string? Problem) Follow(string relative)
    {
        var root = RealFolder(_folder);
        var data = RealFolder(_dataPath);
        var current = root;
        var steps = new Stack<string>(Steps(relative));
        var links = 0;
        while (steps.TryPop(out var step))
        {
            if (step == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                if (!IsInside(current, root))
                {
                    return (null, LinkProblem);
                }

                continue;
            }

            // GetFullPath: on Windows a name has other spellings (a short name, a dot at the end).
            var next = Path.GetFullPath(Path.Combine(current, step));
            if (IsInside(next, data))
            {
                return (null, DataFolderProblem);
            }

            if (!File.GetAttributes(next).HasFlag(FileAttributes.ReparsePoint))
            {
                current = next;
                continue;
            }

            if (new FileInfo(next).LinkTarget is not { Length: > 0 } target || ++links > MaxLinks)
            {
                return (null, LinkProblem);
            }

            if (Path.IsPathRooted(target))
            {
                // The folder may be named by its own path or by the real one behind it (/run and /var/run).
                if (FullPath(target) is not { } full ||
                    (IsInside(full, root) ? root : IsInside(full, _folder) ? _folder : null) is not { } from)
                {
                    return (null, LinkProblem);
                }

                current = root;
                target = Path.GetRelativePath(from, full);
            }

            foreach (var part in Steps(target))
            {
                steps.Push(part);
            }
        }

        return File.GetAttributes(current).HasFlag(FileAttributes.Directory) ? (null, null) : (current, null);
    }

    // Last first, as a stack takes them.
    private static IEnumerable<string> Steps(string path) =>
        path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Where(step => step != ".").Reverse();

    // The folder with every link in its path followed. Only for the folders whoever runs the server chose.
    private static string RealFolder(string folder)
    {
        for (var links = 0; links <= MaxLinks; links++)
        {
            var link = Parents(folder).FirstOrDefault(parent => new DirectoryInfo(parent).LinkTarget is not null);
            if (link is null)
            {
                return folder;
            }

            var target = Path.GetFullPath(new DirectoryInfo(link).LinkTarget!, Path.GetDirectoryName(link)!);
            var rest = Path.GetRelativePath(link, folder);
            folder = Path.TrimEndingDirectorySeparator(rest == "." ? target : Path.Combine(target, rest));
        }

        throw new IOException("Too many links.");
    }

    // The folder and what it's in, outermost first, without the root.
    private static Stack<string> Parents(string folder)
    {
        var parents = new Stack<string>();
        for (var path = folder; Path.GetDirectoryName(path) is { } parent; path = parent)
        {
            parents.Push(path);
        }

        return parents;
    }

    // Whether path is folder or in it, both full paths.
    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder, PathComparison) &&
        (path.Length == folder.Length || Path.EndsInDirectorySeparator(folder) || path[folder.Length] == Path.DirectorySeparatorChar);

    private static bool IsSeparator(char c) => c is '/' or '\\';
}
