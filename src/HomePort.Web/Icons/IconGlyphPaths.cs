using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;

namespace HomePort.Web.Icons;

/// <summary>
/// The outline of an icon-font glyph as SVG path data in a <c>0 0 48 48</c> box, for pages where HomePort's icon fonts
/// aren't loaded (the HomePort bar on a gated app's page). Read from <c>Icons/Fonts/glyphs</c>, which
/// <c>export-glyph-paths.py</c> makes from the bundled fonts; a font is loaded the first time one of its glyphs is asked for.
/// </summary>
internal static class IconGlyphPaths
{
    public const string ViewBox = "0 0 48 48";

    private static readonly ConcurrentDictionary<IconFont, Lazy<Dictionary<int, string>>> Fonts = new();

    /// <summary>The path for <paramref name="glyph"/>, or null when the export has none.</summary>
    public static string? For(IconGlyph glyph)
    {
        if (glyph.Character.Length == 0)
        {
            return null;
        }

        var codepoint = char.ConvertToUtf32(glyph.Character, 0);
        return Fonts.GetOrAdd(glyph.Font, font => new Lazy<Dictionary<int, string>>(() => Load(font))).Value.GetValueOrDefault(codepoint);
    }

    private static Dictionary<int, string> Load(IconFont font)
    {
        var paths = new Dictionary<int, string>();
        using var stream = typeof(IconGlyphPaths).Assembly.GetManifestResourceStream($"IconGlyphs.{font}.txt.gz");
        if (stream is null)
        {
            return paths;
        }

        using var reader = new StreamReader(new GZipStream(stream, CompressionMode.Decompress));
        while (reader.ReadLine() is { } line)
        {
            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && int.TryParse(line.AsSpan(0, space), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var codepoint))
            {
                paths[codepoint] = line[(space + 1)..];
            }
        }

        return paths;
    }
}
