using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Web.Hosting;
using OwnWaters.UI.Controls;

namespace HomePort.Web.Backups;

/// <summary>What an export holds besides its files. Nothing in it is secret: counts come from the database itself.</summary>
internal sealed record BackupManifest
{
    public const int CurrentFormat = 1;

    public int Format { get; init; } = CurrentFormat;

    public DateTime Created { get; init; }

    public string HomePortVersion { get; init; } = string.Empty;

    /// <summary>The newest migration applied to the database in the archive.</summary>
    public string Migration { get; init; } = string.Empty;

    public bool IncludesKeyRing { get; init; }

    public List<BackupManifestFile> Files { get; init; } = [];
}

internal sealed record BackupManifestFile(string Path, long Size);

/// <summary>
/// The payload of an export (docs/backup.md): a gzip-compressed tar inside <see cref="BackupCrypto"/>, holding
/// <c>database/homeport.db</c>, the uploaded images (<c>images/tabs|avatars|signin/</c>), the uploaded CA certificates
/// (<c>certs/</c>), optionally the Data Protection key ring (<c>keys/</c>) and, last, <c>manifest.json</c>. Reading is
/// strict: only regular files at exactly those paths, each once, within <see cref="MaxEntries"/> and
/// <see cref="MaxExtractedBytes"/>, and they must match the manifest.
/// </summary>
internal static partial class BackupArchive
{
    public const string ManifestPath = "manifest.json";
    public const string DatabasePath = "database/homeport.db";
    public const int MaxEntries = 20_000;
    public const long MaxExtractedBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxManifestBytes = 4 * 1024 * 1024;
    private static readonly string CertificatePath = "keys/" + Auth.Oidc.EntraCertificate.FileName;

    /// <summary>Folders under the data folder whose files an export carries (top level only).</summary>
    public static readonly string[] FileFolders = ["images/tabs", "images/avatars", "images/signin", "certs"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// The files of <paramref name="dataPath"/> an export takes: archive path and full path. A file HomePort serves whose
    /// name is a Windows device name (an imported <c>CON.png</c>) refuses the export, since a restore would refuse it
    /// (and leaving it out would lose it); other names outside the layout (temporary <c>.upload-*.tmp</c> files) are
    /// skipped.
    /// </summary>
    public static List<(string Entry, string Source)> CollectFiles(string dataPath, bool includeKeyRing)
    {
        var files = new List<(string, string)>();
        foreach (var folder in FileFolders)
        {
            Add(folder, _ => true);
        }

        if (includeKeyRing)
        {
            Add("keys", name => KeyRingFile().IsMatch(name));
        }

        return files;

        void Add(string folder, Func<string, bool> wanted)
        {
            var directory = new DirectoryInfo(Path.Combine(dataPath, folder.Replace('/', Path.DirectorySeparatorChar)));
            if (!directory.Exists)
            {
                return;
            }

            foreach (var file in directory.EnumerateFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                var entry = $"{folder}/{file.Name}";
                if (!wanted(file.Name))
                {
                    continue;
                }

                if (IsAllowedPath(entry))
                {
                    files.Add((entry, file.FullName));
                }
                else if (PlainName().IsMatch(file.Name) && IsDeviceName(file.Name))
                {
                    throw new BackupArchiveException(
                        $"{entry} can't go into an export: {file.Name.Split('.')[0]} is a reserved device name, so a restore would refuse it. " +
                        "Rename it in the data folder (and point the tab or profile that uses it at the new name) or delete it, then try again.");
                }
            }
        }
    }

    /// <summary>Why an export that would unpack to <paramref name="bytes"/> is refused.</summary>
    public static BackupArchiveException TooLarge(long bytes, long maxBytes) => new(
        $"This export would unpack to {DropZone.FormatSize(bytes)}, but a restore unpacks at most {DropZone.FormatSize(maxBytes)}. Delete unused images, or old audit entries (shorter audit retention), and try again.");

    /// <summary>
    /// Writes the encrypted archive: the database copy, <paramref name="files"/>, then the manifest. Refuses (with
    /// <see cref="BackupArchiveException"/>) an archive <see cref="ExtractAsync"/> would refuse for its size: an Entra
    /// certificate or a manifest over its cap, or more than <paramref name="maxBytes"/> to unpack, the manifest included.
    /// The limits are parameters for tests only.
    /// </summary>
    public static async Task<BackupManifest> WriteAsync(
        Stream output, string passphrase, string databaseCopy, IReadOnlyList<(string Entry, string Source)> files, BackupManifest manifest,
        CancellationToken cancellationToken, int iterations = BackupCrypto.DefaultIterations, long maxBytes = MaxExtractedBytes,
        int maxManifestBytes = MaxManifestBytes)
    {
        var written = new List<BackupManifestFile>();
        await using (var encrypted = BackupCrypto.Encrypt(output, passphrase, iterations))
        {
            await using var gzip = new GZipStream(encrypted, CompressionLevel.Optimal, leaveOpen: true);
            await using var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true);
            foreach (var (entry, source) in files.Prepend((DatabasePath, databaseCopy)))
            {
                await using var content = File.OpenRead(source);
                if (entry == CertificatePath && content.Length > ArchiveSecrets.MaxCertificateBytes)
                {
                    throw new BackupArchiveException(
                        "The Entra sign-in certificate is larger than a restore accepts. Make a new one on the single sign-on page, or export without the key ring, and try again.");
                }
                var item = new PaxTarEntry(TarEntryType.RegularFile, entry)
                {
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    ModificationTime = File.GetLastWriteTimeUtc(source),
                    DataStream = content,
                };
                await tar.WriteEntryAsync(item, cancellationToken);
                written.Add(new BackupManifestFile(entry, content.Length));
            }

            manifest = manifest with { Files = written, IncludesKeyRing = written.Any(f => f.Path.StartsWith("keys/", StringComparison.Ordinal)) };
            var json = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
            if (json.Length > maxManifestBytes)
            {
                throw new BackupArchiveException(
                    $"This export would list {written.Count:N0} files, too many for a restore to read the list. Delete unused tab images or profile pictures and try again.");
            }

            var bytes = written.Sum(f => f.Size) + json.Length;
            if (bytes > maxBytes)
            {
                throw TooLarge(bytes, maxBytes);
            }

            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, ManifestPath)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                ModificationTime = manifest.Created,
                DataStream = new MemoryStream(json),
            }, cancellationToken);
        }

        return manifest;
    }

    /// <summary>
    /// Decrypts <paramref name="input"/> and writes its files under <paramref name="target"/> (an empty, owner-only
    /// folder). Throws <see cref="BackupArchiveException"/> for a wrong passphrase, a changed or cut-short file and anything
    /// outside the layout; the caller deletes <paramref name="target"/> then. Nothing extracted should be used before
    /// this returns, since only the end proves the whole file is authentic.
    /// </summary>
    public static async Task<BackupManifest> ExtractAsync(
        Stream input, string passphrase, string target, CancellationToken cancellationToken, int maxEntries = MaxEntries, long maxBytes = MaxExtractedBytes)
    {
        await using var plain = BackupCrypto.Decrypt(input, passphrase);
        BackupManifest? manifest = null;
        var extracted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var gzip = new GZipStream(plain, CompressionMode.Decompress, leaveOpen: true);

            // Tar headers count too, so a stream of empty entries can't run on for ever.
            await using var limited = new LimitedReadStream(gzip, maxBytes + (maxEntries + 16L) * 3 * 512);
            await using var tar = new TarReader(limited, leaveOpen: true);
            long total = 0;
            while (await tar.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                if (extracted.Count + (manifest is null ? 0 : 1) >= maxEntries)
                {
                    throw new BackupArchiveException($"The archive has more than {maxEntries} files; refused.");
                }

                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                {
                    throw new BackupArchiveException("The archive holds a link, folder or special file; refused.");
                }

                if (!IsAllowedPath(entry.Name))
                {
                    throw new BackupArchiveException("The archive holds a file outside the backup layout; refused.");
                }

                if (manifest is not null)
                {
                    throw new BackupArchiveException("The archive has files after its manifest; refused.");
                }

                if (entry.Length < 0 || entry.Length > maxBytes - total)
                {
                    throw new BackupArchiveException("The archive is too large to restore.");
                }

                if (entry.Name == CertificatePath && entry.Length > ArchiveSecrets.MaxCertificateBytes)
                {
                    throw new BackupArchiveException("The archive's Entra certificate is far larger than one can be; refused.");
                }

                if (entry.Name == ManifestPath)
                {
                    manifest = await ReadManifestAsync(entry, cancellationToken);
                    continue;
                }

                if (!extracted.TryAdd(entry.Name, 0))
                {
                    throw new BackupArchiveException("The archive holds the same file twice; refused.");
                }

                var size = await SaveAsync(entry, target, maxBytes - total, cancellationToken);
                extracted[entry.Name] = size;
                total += size;
            }

            // Read to the very end, so the last chunk's tag is checked: a cut-off archive fails here.
            await limited.CopyToAsync(Stream.Null, cancellationToken);
            await plain.CopyToAsync(Stream.Null, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or EndOfStreamException or JsonException
            or ArgumentException or OverflowException)
        {
            throw new BackupArchiveException("The archive's contents can't be read; it isn't a HomePort backup or it's damaged.");
        }

        if (manifest is null || manifest.Files is null || manifest.Files.Any(f => f is null || f.Path is null))
        {
            throw new BackupArchiveException("The archive has no manifest; it isn't a complete HomePort backup.");
        }

        if (manifest.Format > BackupManifest.CurrentFormat)
        {
            throw new BackupArchiveException("This archive was made by a newer HomePort. Update HomePort first.");
        }

        if (!extracted.ContainsKey(DatabasePath))
        {
            throw new BackupArchiveException("The archive has no database.");
        }

        var listed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (!listed.TryAdd(file.Path, file.Size))
            {
                throw new BackupArchiveException("The archive's manifest lists the same file twice; refused.");
            }
        }

        if (listed.Count != extracted.Count ||
            extracted.Any(file => !listed.TryGetValue(file.Key, out var size) || size != file.Value) ||
            manifest.IncludesKeyRing != extracted.Keys.Any(path => path.StartsWith("keys/", StringComparison.Ordinal)))
        {
            throw new BackupArchiveException("The archive's files don't match its manifest; refused.");
        }

        return manifest;
    }

    /// <summary>
    /// Only the paths an export writes: <c>manifest.json</c>, <c>database/homeport.db</c>, plain file names (letters,
    /// digits, <c>.</c>, <c>_</c>, <c>-</c>, not starting with a dot or ending with one, no device names) directly in
    /// the image and certificate folders, and Data Protection key files. No <c>..</c>, no absolute paths, no backslashes.
    /// </summary>
    public static bool IsAllowedPath(string path)
    {
        if (path is ManifestPath or DatabasePath)
        {
            return true;
        }

        var slash = path.LastIndexOf('/');
        if (slash <= 0)
        {
            return false;
        }

        var (folder, name) = (path[..slash], path[(slash + 1)..]);
        if (folder == "keys")
        {
            return KeyRingFile().IsMatch(name);
        }

        return FileFolders.Contains(folder, StringComparer.Ordinal) && PlainName().IsMatch(name) && !IsDeviceName(name);
    }

    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    private static async Task<BackupManifest> ReadManifestAsync(TarEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Length > MaxManifestBytes || entry.DataStream is null)
        {
            throw new BackupArchiveException("The archive's manifest can't be read.");
        }

        using var buffer = new MemoryStream();
        await new LimitedReadStream(entry.DataStream, MaxManifestBytes).CopyToAsync(buffer, cancellationToken);
        return JsonSerializer.Deserialize<BackupManifest>(buffer.ToArray(), Json)
            ?? throw new BackupArchiveException("The archive's manifest can't be read.");
    }

    private static async Task<long> SaveAsync(TarEntry entry, string target, long budget, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, entry.Name.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root, StringComparison.Ordinal))
        {
            throw new BackupArchiveException("The archive holds a file outside the backup layout; refused.");
        }

        PrivateDirectory.Ensure(Path.GetDirectoryName(path)!);
        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var file = new FileStream(path, create);
        if (entry.DataStream is { } data)
        {
            await new LimitedReadStream(data, Math.Min(budget, entry.Length)).CopyToAsync(file, cancellationToken);
        }

        return file.Length;
    }

    // Data Protection names its keys key-<guid>.xml; the Entra certificate is protected with them, so it travels with them.
    // Data Protection names its keys key-<guid>.xml. The Entra certificate (EntraCertificate.FileName) is protected
    // with them, so it travels with them.
    [GeneratedRegex(@"^(?:key-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.xml|oidc-entra-client\.pfx\.protected)\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyRingFile();

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9._-]{0,158}[A-Za-z0-9_-])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();
}

/// <summary>Reads at most a set number of bytes from a stream, and fails rather than stopping quietly when there are more.</summary>
internal sealed class LimitedReadStream(Stream inner, long limit) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, limit - _read + 1)]);
        return Count(read);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, limit - _read + 1)], cancellationToken);
        return Count(read);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Count(int read)
    {
        _read += read;
        if (_read > limit)
        {
            throw new BackupArchiveException("The archive is too large to restore.");
        }

        return read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
