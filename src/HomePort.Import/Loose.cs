using System.Globalization;

namespace HomePort.Import;

/// <summary>
/// Organizr stores booleans and numbers loosely: <c>1</c>/<c>0</c>, <c>'1'</c>, <c>'true'</c>, <c>'7'</c> (data-model.md §2 and §5).
/// These turn config values and database cells into plain types.
/// </summary>
internal static class Loose
{
    public static bool? Bool(object? value) => value switch
    {
        bool flag => flag,
        int number => number != 0,
        long number => number != 0,
        double number => number != 0,
        string text => text.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "on" or "yes" => true,
            "0" or "false" or "off" or "no" or "" => false,
            _ => null,
        },
        _ => null,
    };

    public static int? Int(object? value) => value switch
    {
        // Boxed ints are HomePort's own defaults (SettingsMap); config and database numbers arrive as long.
        int number => number,
        long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
        double number when number == Math.Floor(number) && number is >= int.MinValue and <= int.MaxValue => (int)number,
        bool flag => flag ? 1 : 0,
        string text when int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
        _ => null,
    };

    public static string? Text(object? value) => value switch
    {
        null => null,
        string text => text,
        bool flag => flag ? "true" : "false",
        int number => number.ToString(CultureInfo.InvariantCulture),
        long number => number.ToString(CultureInfo.InvariantCulture),
        double number => number.ToString(CultureInfo.InvariantCulture),
        byte[] => null,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>Organizr writes <c>YYYY-MM-DD HH:MM:SS</c> (UTC) or ISO <c>YYYY-MM-DDTHH:MM:SSZ</c>.</summary>
    public static DateTime? Time(object? value)
    {
        var text = Text(value)?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
            ? DateTime.SpecifyKind(time, DateTimeKind.Utc)
            : null;
    }
}
