namespace HomePort.Import;

/// <summary>
/// Rewrites Organizr icon and avatar references (docs/spec/api/tabs.md "Icon references") for HomePort and copies the
/// admin's own image files into HomePort's data folder. Organizr's bundled images are never copied; bundled tab icons
/// become <c>dashboard-icons::&lt;name&gt;</c> references (homarr-labs/dashboard-icons, Apache-2.0).
/// </summary>
internal sealed class ImageMapper(string dataPath, string? webRoot, IReadOnlyList<string> uploadedFiles, ImportReport report)
{
    /// <summary>Folders under the data path, also the start of the rewritten references.</summary>
    public const string TabImagesFolder = "images/tabs";
    public const string AvatarsFolder = "images/avatars";

    public const string DashboardIconPrefix = "dashboard-icons::";

    /// <summary>The only Organizr folders (under the web root) files are copied from: tab image uploads and synced avatars.</summary>
    private const string UserTabsSource = "data/userTabs";
    private const string UserAvatarsSource = "plugins/images/userAvatars";

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".ico",
    };

    // Case-sensitive like Organizr's own file system: App.png and app.png are different files.
    private readonly Dictionary<string, string> _uploads = uploadedFiles
        .GroupBy(file => Path.GetFileName(file), StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    // Target path -> source path. Compared without case: the data folder may be on a case-insensitive file system.
    private readonly Dictionary<string, string> _copies = new(StringComparer.OrdinalIgnoreCase);

    // (Source path, HomePort folder) -> HomePort reference, so a file used by several rows is copied once per folder.
    private readonly Dictionary<(string Source, string Folder), string> _references = [];

    // Staged path -> target path, between Stage and MoveStagedIntoPlace.
    private readonly Dictionary<string, string> _staged = new(StringComparer.Ordinal);

    // Image folder -> the files already in it.
    private readonly Dictionary<string, Dictionary<string, string>> _filesOnDisk = new(StringComparer.Ordinal);
    private readonly List<string> _bundled = [];
    private bool _notedIconFonts;

    public int PendingCopies => _copies.Count;

    /// <summary>The HomePort reference for <paramref name="reference"/>, or null when there is nothing usable. <paramref name="owner"/> names the row in messages.</summary>
    public string? Map(string? reference, string owner)
    {
        var value = reference?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (IsHttpUrl(value))
        {
            return value;
        }

        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + value;
        }

        var separator = value.IndexOf("::", StringComparison.Ordinal);
        if (separator > 0)
        {
            var set = value[..separator];
            var name = value[(separator + 2)..];
            if (set.Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                if (IsHttpUrl(name))
                {
                    return name;
                }

                report.Warn($"{owner}: icon URL isn't an absolute http(s) URL, left empty.");
                return null;
            }

            if (!_notedIconFonts && !value.StartsWith(DashboardIconPrefix, StringComparison.OrdinalIgnoreCase))
            {
                _notedIconFonts = true;
                report.Info("Icon font references such as fontawesome::name or materialize::name are kept as they are.");
            }

            return value;
        }

        var path = value.Split('?', '#')[0].Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith('/'))
        {
            path = path.StartsWith('/') ? path[1..] : path[2..];
        }

        // Resolving "..", "." or empty segments could point anywhere; such a reference is never followed.
        if (path.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            report.Warn($"{owner}: image path with '.', '..' or an empty segment isn't followed, left empty.");
            return null;
        }

        if (path.StartsWith(UserTabsSource + "/", StringComparison.OrdinalIgnoreCase))
        {
            return Copy(path, UserTabsSource, TabImagesFolder, owner);
        }

        if (path.StartsWith(UserAvatarsSource + "/", StringComparison.OrdinalIgnoreCase))
        {
            return Copy(path, UserAvatarsSource, AvatarsFolder, owner);
        }

        if (path.StartsWith("plugins/images/tabs/", StringComparison.OrdinalIgnoreCase) && DashboardIcon(path) is { } icon)
        {
            return DashboardIconPrefix + icon;
        }

        _bundled.Add(owner);
        return null;
    }

    /// <summary>One warning for every row whose image was one of Organizr's own (not copied, no HomePort equivalent).</summary>
    public void ReportBundledImages()
    {
        if (_bundled.Count > 0)
        {
            report.Warn($"Organizr's bundled images aren't carried over, so these have no icon until you pick one: {string.Join(", ", _bundled)}.");
        }
    }

    /// <summary>
    /// Copies the files found by <see cref="Map"/> into <paramref name="stagingFolder"/>, nothing in the images folders
    /// yet: <see cref="MoveStagedIntoPlace"/> does that once the database commit has succeeded. Failures are reported.
    /// </summary>
    public void Stage(string stagingFolder)
    {
        foreach (var (target, source) in _copies)
        {
            var staged = Path.Combine(stagingFolder, Path.GetRelativePath(dataPath, target));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                File.Copy(source, staged, overwrite: false);
                _staged[staged] = target;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                report.Warn($"Couldn't copy image {Path.GetFileName(target)}: {exception.Message}");
            }
        }
    }

    /// <summary>Moves the staged files to their places. Targets never exist (see <see cref="Copy"/>), so nothing is replaced.</summary>
    public void MoveStagedIntoPlace()
    {
        foreach (var (staged, target) in _staged)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(staged, target, overwrite: false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                report.Warn($"Couldn't put image {Path.GetFileName(target)} in place: {exception.Message}");
            }
        }

        _staged.Clear();
    }

    private string? Copy(string path, string sourceFolder, string folder, string owner)
    {
        var fileName = path[(sourceFolder.Length + 1)..];
        if (!IsSafeFileName(fileName))
        {
            report.Warn($"{owner}: image '{fileName}' has an unusable file name or type, left empty.");
            return null;
        }

        var source = FindSource(sourceFolder, fileName, owner);
        if (source is null)
        {
            return null;
        }

        if (_references.TryGetValue((source, folder), out var reference))
        {
            return reference;
        }

        // Never overwrite a file HomePort already has: a name is free when nothing uses it (compared without case,
        // the data folder may be on a case-insensitive file system) or the file there is this very image, from an
        // earlier import. So re-imports keep their names and other images are left alone.
        var onDisk = FilesIn(folder);
        var target = TargetName(fileName, name =>
            _copies.ContainsKey(Path.Combine(dataPath, folder, name)) ||
            (onDisk.TryGetValue(name, out var existing) && !(Path.GetFileName(existing) == name && SameContent(existing, source))));
        var wanted = TargetName(fileName, _ => false);
        if (target != wanted && onDisk.ContainsKey(wanted))
        {
            report.Warn($"{owner}: HomePort already has a different {folder}/{wanted}, so this image is imported as {target}.");
        }

        if (!onDisk.ContainsKey(target))
        {
            _copies[Path.Combine(dataPath, folder, target)] = source;
        }

        return _references[(source, folder)] = $"{folder}/{target}";
    }

    /// <summary>The files already in one of HomePort's image folders, by name without case.</summary>
    private Dictionary<string, string> FilesIn(string folder)
    {
        if (!_filesOnDisk.TryGetValue(folder, out var files))
        {
            var path = Path.Combine(dataPath, folder);
            files = (Directory.Exists(path) ? Directory.GetFiles(path) : [])
                .GroupBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            _filesOnDisk[folder] = files;
        }

        return files;
    }

    private static bool SameContent(string a, string b) =>
        new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

    /// <summary>
    /// A file name HomePort serves (ASCII letters, digits, '-' and '_', starting with a letter or digit) that no other
    /// copied file uses, compared without case: App.png and app.png become App.png and app-2.png.
    /// </summary>
    internal static string TargetName(string fileName, Func<string, bool> isTaken)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var stem = new string([.. Path.GetFileNameWithoutExtension(fileName).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')]).Trim('-', '_');
        stem = stem.Length == 0 ? "image" : stem.Length > 150 ? stem[..150] : stem;
        var name = stem + extension;
        for (var number = 2; isTaken(name); number++)
        {
            name = $"{stem}-{number}{extension}";
        }

        return name;
    }

    /// <summary>
    /// The file in the web root's <paramref name="sourceFolder"/> (and nowhere else), or else the upload of that name.
    /// Symbolic links (on the file or any folder below the web root) are refused: one could point at config.php or
    /// anything else the importer can read.
    /// </summary>
    private string? FindSource(string sourceFolder, string fileName, string owner)
    {
        if (webRoot is not null)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(webRoot));
            var allowed = Path.GetFullPath(Path.Combine(root, sourceFolder));
            var candidate = Path.GetFullPath(Path.Combine(allowed, fileName));
            if (string.Equals(Path.GetDirectoryName(candidate), Path.TrimEndingDirectorySeparator(allowed), StringComparison.Ordinal) && File.Exists(candidate))
            {
                if (HasLink(candidate, root))
                {
                    report.Warn($"{owner}: image file {fileName} is a symbolic link (or sits in a linked folder), so it isn't copied.");
                    return null;
                }

                return candidate;
            }
        }

        var upload = _uploads.GetValueOrDefault(fileName);
        if (upload is null)
        {
            // Uploads from a case-insensitive file system may have changed case; only an unambiguous match counts.
            var matches = _uploads.Where(u => string.Equals(u.Key, fileName, StringComparison.OrdinalIgnoreCase)).ToList();
            upload = matches.Count == 1 ? matches[0].Value : null;
        }

        if (upload is not null && HasLink(upload, Path.GetDirectoryName(upload)!))
        {
            report.Warn($"{owner}: image file {fileName} is a symbolic link, so it isn't copied.");
            return null;
        }

        if (upload is null)
        {
            report.Warn($"{owner}: image file {fileName} wasn't found (point the importer at Organizr's web root or upload it), left empty.");
        }

        return upload;
    }

    /// <summary>Whether <paramref name="path"/> or any folder between it and <paramref name="root"/> is a link or other reparse point.</summary>
    private static bool HasLink(string path, string root)
    {
        for (var current = path; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            var info = new FileInfo(current);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsSafeFileName(string fileName) =>
        fileName.Length is > 0 and <= 200 &&
        fileName is not ("." or "..") &&
        fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        fileName.IndexOfAny([':', '/', '\\']) < 0 &&
        ImageExtensions.Contains(Path.GetExtension(fileName));

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>The dashboard-icons name for a bundled tab image: its file name, lowercase, without the extension.</summary>
    private static string? DashboardIcon(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).Trim().ToLowerInvariant();
        return name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? name : null;
    }
}