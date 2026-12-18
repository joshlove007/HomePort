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
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".ico", ".bmp",
    };

    private readonly Dictionary<string, string> _uploads = uploadedFiles
        .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key!, g => g.First(), StringComparer.OrdinalIgnoreCase);

    // Target path -> source path.
    private readonly Dictionary<string, string> _copies = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>Copies the files found by <see cref="Map"/>. Failures are reported, not thrown.</summary>
    public void CopyFiles()
    {
        foreach (var (target, source) in _copies)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                report.Warn($"Couldn't copy image {Path.GetFileName(target)}: {exception.Message}");
            }
        }
    }

    private string? Copy(string path, string sourceFolder, string folder, string owner)
    {
        var fileName = path[(sourceFolder.Length + 1)..];
        if (!IsSafeFileName(fileName))
        {
            report.Warn($"{owner}: image '{fileName}' has an unusable file name or type, left empty.");
            return null;
        }

        var source = FindSource(sourceFolder, fileName);
        if (source is null)
        {
            report.Warn($"{owner}: image file {fileName} wasn't found (point the importer at Organizr's web root or upload it), left empty.");
            return null;
        }

        _copies[Path.Combine(dataPath, folder, fileName)] = source;
        return $"{folder}/{fileName}";
    }

    /// <summary>The file in the web root's <paramref name="sourceFolder"/> (and nowhere else), or else the upload of that name.</summary>
    private string? FindSource(string sourceFolder, string fileName)
    {
        if (webRoot is not null)
        {
            var allowed = Path.GetFullPath(Path.Combine(webRoot, sourceFolder));
            var candidate = Path.GetFullPath(Path.Combine(allowed, fileName));
            if (string.Equals(Path.GetDirectoryName(candidate), Path.TrimEndingDirectorySeparator(allowed), StringComparison.Ordinal) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return _uploads.GetValueOrDefault(fileName);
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