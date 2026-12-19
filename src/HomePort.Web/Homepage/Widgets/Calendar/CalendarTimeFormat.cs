using System.Globalization;
using System.Text;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>
/// Event times as <c>calendarTimeFormat</c> asks, a small subset of the moment.js / FullCalendar tokens Organizr's value
/// uses: <c>H</c> <c>HH</c> (24-hour), <c>h</c> <c>hh</c> (12-hour), <c>mm</c>, <c>t</c> (<c>a</c>/<c>p</c>),
/// <c>tt</c> and <c>a</c> (<c>am</c>/<c>pm</c>), <c>A</c> (<c>AM</c>/<c>PM</c>); a part in brackets is left out when the
/// minutes are zero (<c>h(:mm)t</c> gives <c>7p</c> and <c>7:30p</c>). Anything else is copied as it is.
/// </summary>
public static class CalendarTimeFormat
{
    public const string Default = "h(:mm)t";

    public const int MaxLength = 40;

    /// <summary>The formats the settings page offers, with an example.</summary>
    public static IReadOnlyList<(string Format, string Example)> Presets { get; } =
    [
        ("h(:mm)t", "7p, 7:30p"),
        ("h(:mm)a", "7pm, 7:30pm"),
        ("h:mm A", "7:00 PM"),
        ("HH:mm", "19:00"),
    ];

    public static string Format(TimeOnly time, string? format)
    {
        format = string.IsNullOrWhiteSpace(format) || format.Length > MaxLength ? Default : format;
        var text = new StringBuilder();
        var optional = false;
        var hour12 = time.Hour % 12 == 0 ? 12 : time.Hour % 12;
        var pm = time.Hour >= 12;
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            var run = 1;
            while (i + run < format.Length && format[i + run] == c)
            {
                run++;
            }

            if (c == '(')
            {
                optional = time.Minute == 0;
                continue;
            }

            if (c == ')')
            {
                optional = false;
                continue;
            }

            if (optional)
            {
                continue;
            }

            var token = c switch
            {
                'H' => time.Hour.ToString(run >= 2 ? "00" : "0", CultureInfo.InvariantCulture),
                'h' => hour12.ToString(run >= 2 ? "00" : "0", CultureInfo.InvariantCulture),
                'm' => time.Minute.ToString("00", CultureInfo.InvariantCulture),
                't' => run >= 2 ? (pm ? "pm" : "am") : (pm ? "p" : "a"),
                'a' => pm ? "pm" : "am",
                'A' => pm ? "PM" : "AM",
                _ => new string(c, run),
            };
            text.Append(token);
            i += run - 1;
        }

        return text.ToString();
    }
}
