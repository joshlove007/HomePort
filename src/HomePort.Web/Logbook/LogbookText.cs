using System.Globalization;
using System.Text;

namespace HomePort.Web.Logbook;

/// <summary>The character rules for names and untrusted text (docs/logbook-events.md §2.5).</summary>
internal static class LogbookText
{
    public const string Unusual = "(hidden: unusual characters)";

    /// <summary>
    /// No control, format, private-use or surrogate characters, no line or paragraph separators, and no space but U+0020,
    /// which can't be first or last.
    /// </summary>
    public static bool IsPlain(string text) =>
        !text.StartsWith(' ') && !text.EndsWith(' ') && !text.EnumerateRunes().Any(rune => rune.Value != ' ' && Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator);

    /// <summary>
    /// JSON text with its invisible format characters (a change of direction, say) as <c>\u</c> escapes, so they're seen and
    /// do nothing. The JSON writer already escapes control characters, line breaks and tabs, but not these.
    /// </summary>
    public static string EscapeFormat(string json)
    {
        var text = new StringBuilder(json.Length);
        foreach (var rune in json.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
            {
                text.Append(rune);
                continue;
            }

            foreach (var unit in rune.ToString())
            {
                text.Append(CultureInfo.InvariantCulture, $"\\u{(int)unit:X4}");
            }
        }

        return text.ToString();
    }
}
