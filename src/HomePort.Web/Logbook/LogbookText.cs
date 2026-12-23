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
}
