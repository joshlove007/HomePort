using System.Globalization;
using System.Text;
using HomePort.Web.Admin.Audit;

namespace HomePort.Web.Logbook;

/// <summary>The character rules for names and untrusted text (docs/logbook-events.md §2.5).</summary>
internal static class LogbookText
{
    public const string Unusual = "(hidden: unusual characters)";
    public const string Credential = "(hidden: looks like a credential)";

    /// <summary>
    /// A name or untrusted text as HomePort shows it (docs/logbook-events.md §2.5): hidden whole when it holds characters or
    /// spaces the rules don't allow, shows nothing at all, or looks like a credential, also once percent-decoded.
    /// </summary>
    public static string Name(string text) =>
        !IsPlain(text) || text.EnumerateRunes().All(IsBlank) ? Unusual
        : AuditRedaction.LooksSecret(text) || AuditRedaction.LooksSecret(Uri.UnescapeDataString(text)) ? Credential
        : text;

    // Letters and symbols that are drawn as nothing (Hangul fillers, the empty Braille pattern, the null notehead), and marks
    // and unassigned characters, which show nothing on their own.
    private static bool IsBlank(Rune rune) => rune.Value is ' ' or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800 or 0x1D159 ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.OtherNotAssigned;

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
