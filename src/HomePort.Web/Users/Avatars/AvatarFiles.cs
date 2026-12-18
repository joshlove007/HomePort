using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Profile pictures stored in <c>&lt;DataPath&gt;/images/avatars</c> (served to signed-in users at
/// <c>/images/avatars/&lt;file&gt;</c>, see <see cref="TabsEndpoints"/>). A user's <see cref="User.Image"/> then reads
/// <c>images/avatars/&lt;file&gt;?v=&lt;version&gt;</c>. Synced pictures get a random name; pictures people upload
/// themselves start with <see cref="UploadPrefix"/>, which is how sync tells a hand-picked picture from its own.
/// </summary>
internal sealed class AvatarFiles(HomePortOptions options, IWebHostEnvironment environment)
{
    public const string ReferencePrefix = "images/avatars/";

    public const string UploadPrefix = "upload-";

    public const int MaxBytes = 5 * 1024 * 1024;

    public string Folder => Path.Combine(options.ResolvedDataPath, "images", "avatars");

    /// <summary>The file extension for a complete, well-formed JPEG, PNG, GIF or WebP image (checked from its bytes, see <see cref="ImageCheck"/>), or null for anything else.</summary>
    public static string? Sniff(ReadOnlySpan<byte> bytes) =>
        bytes.Length is > 0 and <= MaxBytes && IconFiles.Sniff(bytes) is { } extension && extension != ".ico" && ImageCheck.IsWellFormed(bytes, extension) ? extension : null;

    /// <summary>A short cache buster that changes with the picture's bytes.</summary>
    public static string Version(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes))[..8];

    /// <summary>
    /// Writes the picture under a new random name and returns its reference (<c>images/avatars/&lt;file&gt;?v=...</c>),
    /// or null when it isn't a supported image.
    /// </summary>
    public async Task<string?> SaveAsync(byte[] bytes, bool upload, CancellationToken cancellationToken)
    {
        if (Sniff(bytes) is not { } extension)
        {
            return null;
        }

        var name = (upload ? UploadPrefix : string.Empty) + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + extension;
        Directory.CreateDirectory(Folder);
        await File.WriteAllBytesAsync(Path.Combine(Folder, name), bytes, cancellationToken);
        return $"{ReferencePrefix}{name}?v={Version(bytes)}";
    }

    /// <summary>The file name a reference to this folder names (<c>images/avatars/x.png?v=1</c> or <c>/images/avatars/x.png</c>), else null.</summary>
    public static string? FileOf(string? reference)
    {
        var path = StripQuery(reference?.Trim() ?? string.Empty).TrimStart('/');
        return path.StartsWith(ReferencePrefix, StringComparison.Ordinal) && TabIcons.IsUploadFileName(path[ReferencePrefix.Length..])
            ? path[ReferencePrefix.Length..]
            : null;
    }

    /// <summary>A picture sync stored (or an import copied from Organizr's synced avatars), not one somebody uploaded.</summary>
    public static bool IsSynced(string? reference) =>
        FileOf(reference) is { } file && !file.StartsWith(UploadPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether a reference that isn't an absolute URL points at a file that's there: images in the data folder
    /// (<c>images/avatars</c>, <c>images/tabs</c>) or anything else under the web root. Absolute URLs count as present.
    /// </summary>
    public bool LocalFileExists(string reference)
    {
        reference = reference.Trim();
        if (reference.Contains("://", StringComparison.Ordinal) || reference.StartsWith("//", StringComparison.Ordinal) ||
            reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var path = StripQuery(reference).TrimStart('/');
        foreach (var folder in new[] { "avatars", "tabs" })
        {
            var prefix = $"images/{folder}/";
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                var file = path[prefix.Length..];
                return TabIcons.IsUploadFileName(file) && File.Exists(Path.Combine(options.ResolvedDataPath, "images", folder, file));
            }
        }

        return path.Length > 0 && !path.Contains("..", StringComparison.Ordinal) && environment.WebRootFileProvider.GetFileInfo(path).Exists;
    }

    /// <summary>
    /// Deletes the file <paramref name="reference"/> names in this folder unless an image reference anywhere still
    /// mentions it (users, groups, tabs, categories, bookmarks): the importer can point several of them at one file.
    /// </summary>
    public async Task DeleteIfUnusedAsync(HomePortDb db, string? reference, CancellationToken cancellationToken)
    {
        if (FileOf(reference) is not { } file)
        {
            return;
        }

        // A substring match keeps the file for any form of reference (with or without "/" or "?v=", inside "url::...").
        var stored = ReferencePrefix + file;
        if (await db.Users.AnyAsync(x => x.Image!.Contains(stored), cancellationToken) ||
            await db.Groups.AnyAsync(x => x.Image!.Contains(stored), cancellationToken) ||
            await db.Tabs.AnyAsync(x => x.Image!.Contains(stored), cancellationToken) ||
            await db.Categories.AnyAsync(x => x.Image!.Contains(stored), cancellationToken) ||
            await db.Bookmarks.AnyAsync(x => x.Image!.Contains(stored), cancellationToken))
        {
            return;
        }

        Delete(stored);
    }

    /// <summary>
    /// Deletes files in this folder that no image reference mentions (see <see cref="DeleteIfUnusedAsync"/>) and that
    /// were last written before <paramref name="writtenBefore"/>, so a picture being stored right now is never taken.
    /// Catches what a single cleanup can miss (deleted users, images changed elsewhere). Returns how many went.
    /// </summary>
    public async Task<int> SweepOrphansAsync(HomePortDb db, DateTime writtenBefore, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Folder))
        {
            return 0;
        }

        var candidates = new DirectoryInfo(Folder).EnumerateFiles()
            .Where(file => TabIcons.IsUploadFileName(file.Name) && file.LastWriteTimeUtc < writtenBefore)
            .Select(file => file.Name)
            .ToList();
        if (candidates.Count == 0)
        {
            return 0;
        }

        var references = new List<string?>();
        references.AddRange(await db.Users.AsNoTracking().Where(x => x.Image!.Contains(ReferencePrefix)).Select(x => x.Image).ToListAsync(cancellationToken));
        references.AddRange(await db.Groups.AsNoTracking().Where(x => x.Image!.Contains(ReferencePrefix)).Select(x => x.Image).ToListAsync(cancellationToken));
        references.AddRange(await db.Tabs.AsNoTracking().Where(x => x.Image!.Contains(ReferencePrefix)).Select(x => x.Image).ToListAsync(cancellationToken));
        references.AddRange(await db.Categories.AsNoTracking().Where(x => x.Image!.Contains(ReferencePrefix)).Select(x => x.Image).ToListAsync(cancellationToken));
        references.AddRange(await db.Bookmarks.AsNoTracking().Where(x => x.Image!.Contains(ReferencePrefix)).Select(x => x.Image).ToListAsync(cancellationToken));

        var deleted = 0;
        foreach (var name in candidates)
        {
            var stored = ReferencePrefix + name;
            if (!references.Any(reference => reference!.Contains(stored, StringComparison.Ordinal)))
            {
                Delete(stored);
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>Removes a file this class wrote, for a picture that ended up unused. A file that's busy (being served on Windows) stays.</summary>
    public void Delete(string reference)
    {
        if (FileOf(reference) is { } file)
        {
            try
            {
                File.Delete(Path.Combine(Folder, file));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A leftover file is harmless: nothing refers to it any more.
            }
        }
    }

    private static string StripQuery(string reference)
    {
        var end = reference.IndexOfAny(['?', '#']);
        return end < 0 ? reference : reference[..end];
    }
}
