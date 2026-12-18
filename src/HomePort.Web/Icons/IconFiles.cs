using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HomePort.Web.Hosting;

namespace HomePort.Web.Icons;

/// <summary>
/// The icon references the admin pages write for tabs, categories and groups, in the formats the portal reads:
/// an absolute http(s) image URL, <c>dashboard-icons::&lt;name&gt;</c> for a homarr-labs/dashboard-icons logo
/// (Apache-2.0), or <c>images/tabs/&lt;file&gt;</c> for an upload kept in <c>&lt;data path&gt;/images/tabs</c>
/// (the portal serves that folder).
/// </summary>
internal static partial class IconFiles
{
    public const string DashboardIconsPrefix = "dashboard-icons::";

    public const string UploadReferencePrefix = "images/tabs/";

    public const long MaxBytes = 1024 * 1024;

    /// <summary>The public jsDelivr CDN of dashboard-icons (see its README, "Direct Links").</summary>
    public const string DashboardIconsBase = "https://cdn.jsdelivr.net/gh/homarr-labs/dashboard-icons/";

    public static string Folder(HomePortOptions options) => Path.Combine(options.ResolvedDataPath, "images", "tabs");

    /// <summary><c>dashboard-icons::plex</c> for the name <c>plex</c>; null when it isn't a valid icon name (lower case letters, digits, dashes).</summary>
    public static string? DashboardIconReference(string? name)
    {
        name = name?.Trim().ToLowerInvariant();
        return name is not null && DashboardIconName().IsMatch(name) ? DashboardIconsPrefix + name : null;
    }

    /// <summary>
    /// Where a browser can load the icon for a preview: http(s) URLs as they are, dashboard-icons logos (also bare
    /// names) from the CDN, uploads from <c>/images/tabs/</c>. Null for anything else (for example Organizr font icons).
    /// </summary>
    public static string? PreviewUrl(string? reference)
    {
        reference = reference?.Trim();
        if (string.IsNullOrEmpty(reference))
        {
            return null;
        }

        if (reference.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || reference.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return reference;
        }

        if (reference.StartsWith(UploadReferencePrefix, StringComparison.Ordinal))
        {
            return "/" + reference;
        }

        var name = reference.StartsWith(DashboardIconsPrefix, StringComparison.Ordinal) ? reference[DashboardIconsPrefix.Length..] : reference;
        return DashboardIconName().IsMatch(name) ? $"{DashboardIconsBase}svg/{name}.svg" : null;
    }

    /// <summary>
    /// Stores an uploaded image under a random name and returns its icon reference, or null when it is too big or not a
    /// PNG, JPEG, GIF, WebP or ICO image (checked from the bytes, not the file name). SVG is refused: it can carry script.
    /// </summary>
    public static async Task<string?> SaveAsync(HomePortOptions options, Stream upload, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await upload.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        if (Sniff(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)) is not { } extension)
        {
            return null;
        }

        var folder = Directory.CreateDirectory(Folder(options));
        var name = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + extension;
        await File.WriteAllBytesAsync(Path.Combine(folder.FullName, name), buffer.ToArray(), cancellationToken);
        return UploadReferencePrefix + name;
    }

    /// <summary>The file extension matching the image's signature, or null when it's not a supported image.</summary>
    internal static string? Sniff(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => ".png",
        [0xFF, 0xD8, 0xFF, ..] => ".jpg",
        [0x47, 0x49, 0x46, 0x38, ..] => ".gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => ".webp",
        [0x00, 0x00, 0x01, 0x00, ..] => ".ico",
        _ => null,
    };

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex DashboardIconName();
}
