using System.Security.Cryptography;
using System.Xml;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Users.Avatars;

namespace HomePort.Web.Dock;

/// <summary>
/// HomePort's copies of docked apps' section icons (protocol 1.3 §8.2, §11.2), taken only when an admin docks the app or
/// checks it for updates. They're files in <c>images/tabs</c> named after their content, so the same icon is kept once and
/// a changed one gets a new address. Pages only show them with <c>&lt;img&gt;</c>.
/// </summary>
internal static class DockIcons
{
    private const string Svg = "http://www.w3.org/2000/svg";

    /// <summary>
    /// Copies <paramref name="manifest"/>'s section icons and returns the file names by section id. An icon that can't be
    /// had now keeps the copy in <paramref name="current"/> when its path is still the same; otherwise the section has none.
    /// </summary>
    public static async Task<Dictionary<string, string>> CopyAsync(IServiceProvider services, DockManifest manifest, DockApp? current, Uri host,
        CancellationToken cancellationToken)
    {
        var sections = manifest.Sections.Where(s => s.Icon is not null).DistinctBy(s => s.Id).ToList();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (sections.Count == 0)
        {
            return files;
        }

        var before = current is not null && current.Origin == manifest.Origin ? DockManifest.FromSnapshot(current.Manifest, current.Origin) : null;
        var fetched = await services.GetRequiredService<DockFetch>().SectionIconsAsync(manifest.Origin, [.. sections.Select(s => s.Icon!)], host, cancellationToken);
        foreach (var section in sections)
        {
            if (fetched.TryGetValue(section.Icon!, out var icon) && IsUsable(icon.Bytes, icon.Extension) &&
                await SaveAsync(services.GetRequiredService<HomePortOptions>(), icon.Bytes, icon.Extension, cancellationToken) is { } file)
            {
                files[section.Id] = file;
            }
            else if (before?.Sections.FirstOrDefault(s => s.Id == section.Id)?.Icon == section.Icon && current!.SectionIcons.TryGetValue(section.Id, out var kept))
            {
                files[section.Id] = kept;
            }
        }

        return files;
    }

    /// <summary>A well-formed PNG, or an SVG that is only a drawing.</summary>
    internal static bool IsUsable(byte[] bytes, string extension) => extension switch
    {
        ".png" => ImageCheck.IsWellFormed(bytes, ".png"),
        ".svg" => IsPlainSvg(bytes),
        _ => false,
    };

    // An <img> runs no scripts and loads nothing, and TabsEndpoints serves SVGs with a CSP that does the same; refusing
    // these as well keeps such a file out of the data folder altogether.
    private static bool IsPlainSvg(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = true;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction)
                {
                    return false;
                }

                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if ((root && (reader.LocalName != "svg" || reader.NamespaceURI != Svg)) ||
                    reader.LocalName.ToLowerInvariant() is "script" or "foreignobject" or "iframe" or "object" or "embed")
                {
                    return false;
                }

                root = false;
                while (reader.MoveToNextAttribute())
                {
                    if (reader.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                        (reader.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase) && !reader.Value.TrimStart().StartsWith('#')))
                    {
                        return false;
                    }
                }
            }

            return !root;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static async Task<string?> SaveAsync(HomePortOptions options, byte[] bytes, string extension, CancellationToken cancellationToken)
    {
        var name = "dock-" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..32] + extension;
        try
        {
            var folder = Directory.CreateDirectory(IconFiles.Folder(options)).FullName;
            var path = Path.Combine(folder, name);
            if (!File.Exists(path))
            {
                // Written beside it first, so a half-written file never gets the name.
                var partial = Path.Combine(folder, $"{Guid.NewGuid():N}.partial");
                try
                {
                    await File.WriteAllBytesAsync(partial, bytes, cancellationToken);
                    File.Move(partial, path, overwrite: true);
                }
                finally
                {
                    File.Delete(partial);
                }
            }

            return name;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An icon is never worth failing the docking for.
            return null;
        }
    }
}
