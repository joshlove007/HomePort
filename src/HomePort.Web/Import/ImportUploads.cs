using System.Collections.Concurrent;
using HomePort.Import;
using HomePort.Web.Hosting;

namespace HomePort.Web.Import;

/// <summary>
/// The wizard's uploaded files: one owner-only folder per page visit under <c>&lt;data&gt;/import/upload-&lt;id&gt;</c>,
/// created on first use and deleted after the import or when the page goes away. While a page holds its folder, the
/// folder is leased, so the clean-up of abandoned uploads never removes it, however long the page stays open.
/// </summary>
internal sealed class ImportUploads(string dataPath) : IDisposable
{
    // Upload folders of pages that are still open.
    private static readonly ConcurrentDictionary<string, byte> Leased = new(StringComparer.Ordinal);

    private readonly List<string> _images = [];
    private string? _folder;

    public string DatabasePath => Path.Combine(Folder, "organizr.db");

    public string ConfigPath => Path.Combine(Folder, "config.php");

    public IReadOnlyList<string> Images => _images;

    /// <summary>The upload folder, created (owner-only) the first time anything asks for it.</summary>
    public string Folder
    {
        get
        {
            if (_folder is null)
            {
                _folder = PrivateDirectory.Ensure(Path.Combine(WorkFolder(dataPath), $"upload-{Guid.NewGuid():N}")).FullName;
                Leased[_folder] = 0;
            }

            return _folder;
        }
    }

    public Task SaveDatabaseAsync(Stream content, CancellationToken cancellationToken = default) => SaveAsync(content, DatabasePath, cancellationToken);

    public Task SaveConfigAsync(Stream content, CancellationToken cancellationToken = default) => SaveAsync(content, ConfigPath, cancellationToken);

    /// <returns>False when <paramref name="fileName"/> isn't a plain file name (nothing is saved).</returns>
    public async Task<bool> SaveImageAsync(string fileName, Stream content, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(fileName);
        if (name.Length == 0 || name != fileName || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        var path = Path.Combine(PrivateDirectory.Ensure(Path.Combine(Folder, "images")).FullName, name);
        await SaveAsync(content, path, cancellationToken);
        if (!_images.Contains(path))
        {
            _images.Add(path);
        }

        return true;
    }

    public void Delete()
    {
        if (_folder is not null)
        {
            TryDelete(_folder);
            Leased.TryRemove(_folder, out _);
            _folder = null;
        }

        _images.Clear();
    }

    public void Dispose() => Delete();

    /// <summary>Removes uploads older than an hour that no open page holds: left by pages that closed before they could clean up.</summary>
    public static void DeleteAbandoned(string dataPath, DateTime utcNow)
    {
        foreach (var folder in Directory.GetDirectories(WorkFolder(dataPath), "upload-*"))
        {
            if (!Leased.ContainsKey(Path.GetFullPath(folder)) && Directory.GetLastWriteTimeUtc(folder) < utcNow.AddHours(-1))
            {
                TryDelete(folder);
            }
        }
    }

    private static string WorkFolder(string dataPath) =>
        PrivateDirectory.Ensure(Path.Combine(dataPath, OrganizrImport.WorkFolderName)).FullName;

    private static async Task SaveAsync(Stream content, string path, CancellationToken cancellationToken)
    {
        await using var target = File.Create(path);
        await content.CopyToAsync(target, cancellationToken);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
