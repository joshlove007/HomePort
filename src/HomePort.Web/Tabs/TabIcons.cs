using HomePort.Web.Icons;

namespace HomePort.Web.Tabs;

/// <summary>
/// What to show for an icon reference: an image URL, (for <c>alphanumeric::</c>) a few letters, or a glyph of a
/// bundled icon font. A glyph icon's <see cref="Url"/> is the generic icon, for places that can only show images.
/// </summary>
public sealed record TabIcon(string? Url, string? Text = null, IconGlyph? Glyph = null)
{
    /// <summary>HomePort's own generic icon, used when a reference can't be shown.</summary>
    public const string FallbackUrl = "/icons/tab.svg";

    public static TabIcon Fallback { get; } = new(FallbackUrl);
}

/// <summary>
/// Turns an icon reference (tabs, categories; format in docs/spec/api/tabs.md "Icon references") into something
/// HomePort can show. Icon-font references (<c>fontawesome::cog</c>, <c>materialize::home</c>, ...) become glyphs of
/// the bundled fonts (<see cref="IconFonts"/>); names they don't know get the generic icon. App logos come from
/// homarr-labs/dashboard-icons (Apache-2.0).
/// </summary>
internal static class TabIcons
{
    public const string DashboardIconsBase = "https://cdn.jsdelivr.net/gh/homarr-labs/dashboard-icons/svg/";

    /// <summary>Where uploaded tab images are served from (files in <c>&lt;DataPath&gt;/images/tabs</c>).</summary>
    public const string UploadPath = "/images/tabs/";

    /// <summary>Where imported avatars are served from (files in <c>&lt;DataPath&gt;/images/avatars</c>, signed-in users only).</summary>
    public const string AvatarPath = "/images/avatars/";

    private static readonly string[] UploadFolders = ["images/tabs/", "data/userTabs/"];
    private const string BundledFolder = "plugins/images/tabs/";

    public static TabIcon Resolve(string? reference)
    {
        reference = reference?.Trim();
        if (string.IsNullOrEmpty(reference))
        {
            return TabIcon.Fallback;
        }

        // Absolute URLs first: an IPv6 host or a query can contain "::" without being an icon set.
        if (HasScheme(reference) || reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return FromUrl(reference);
        }

        var separator = reference.IndexOf("::", StringComparison.Ordinal);
        if (separator > 0)
        {
            var name = reference[(separator + 2)..].Trim();
            var set = reference[..separator].ToLowerInvariant();
            return set switch
            {
                "url" => FromUrl(name),
                "alphanumeric" when name.Length > 0 => new TabIcon(null, name.Length > 3 ? name[..3] : name),
                "dashboard-icons" or "dashboard" => DashboardIcon(name),
                _ => IconFonts.Resolve(set, name) is { } glyph ? new TabIcon(TabIcon.FallbackUrl, null, glyph) : TabIcon.Fallback,
            };
        }

        if (reference.StartsWith('/') && !reference.StartsWith("//", StringComparison.Ordinal))
        {
            return new TabIcon(reference);
        }

        foreach (var folder in UploadFolders)
        {
            if (reference.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            {
                var file = reference[folder.Length..];
                return IsUploadFileName(file) ? new TabIcon(UploadPath + file) : TabIcon.Fallback;
            }
        }

        // Organizr's bundled app images aren't shipped; their file names are usually the app name, as in dashboard-icons.
        if (reference.StartsWith(BundledFolder, StringComparison.OrdinalIgnoreCase))
        {
            return DashboardIcon(Path.GetFileNameWithoutExtension(reference[BundledFolder.Length..]));
        }

        return DashboardIcon(reference);
    }

    /// <summary>A plain file name with an image extension, nothing that could leave the folder.</summary>
    public static bool IsUploadFileName(string file) =>
        file.Length is > 0 and <= 200 &&
        char.IsAsciiLetterOrDigit(file[0]) &&
        file.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' || c is '-' || c is '_') &&
        !file.Contains("..", StringComparison.Ordinal) &&
        ContentType(file) is not null;

    public static string? ContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        _ => null,
    };

    /// <summary>Whether <paramref name="url"/> points at the logo collection.</summary>
    public static bool IsDashboardIcon(string? url) => url?.StartsWith(DashboardIconsBase, StringComparison.Ordinal) == true;

    /// <summary>
    /// A dashboard-icons logo by name for the admin pages (widgets, single sign-on providers, menu entries): the generic
    /// icon, never a broken image, when the bundled name list doesn't have it.
    /// </summary>
    public static TabIcon Logo(string? name) =>
        name is { Length: > 0 } && DashboardIcons.Has(name) ? DashboardIcon(name) : TabIcon.Fallback;

    /// <summary>
    /// <paramref name="icon"/>, unless it's a dashboard-icons logo the bundled name list doesn't have: then the generic
    /// icon, so a name that only looks like a logo never shows as a broken image.
    /// </summary>
    public static TabIcon Known(TabIcon icon) =>
        IsDashboardIcon(icon.Url) && !DashboardIcons.Has(icon.Url![DashboardIconsBase.Length..^".svg".Length]) ? TabIcon.Fallback : icon;

    /// <summary>Starts with <c>scheme://</c> (a letter, then letters, digits, <c>+ - .</c>).</summary>
    private static bool HasScheme(string reference)
    {
        var end = reference.IndexOf("://", StringComparison.Ordinal);
        return end > 0 &&
               char.IsAsciiLetter(reference[0]) &&
               reference[..end].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.');
    }

    private static TabIcon FromUrl(string url) =>
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            ? new TabIcon(url)
            : TabIcon.Fallback;

    /// <summary>dashboard-icons names are lowercase with dashes, for example <c>home-assistant</c>.</summary>
    private static TabIcon DashboardIcon(string name)
    {
        name = name.Trim().ToLowerInvariant().Replace(' ', '-').Replace('_', '-');
        if (name.EndsWith(".svg", StringComparison.Ordinal) || name.EndsWith(".png", StringComparison.Ordinal))
        {
            name = name[..^4];
        }

        return name.Length is > 0 and <= 100 && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            ? new TabIcon(DashboardIconsBase + name + ".svg")
            : TabIcon.Fallback;
    }
}
