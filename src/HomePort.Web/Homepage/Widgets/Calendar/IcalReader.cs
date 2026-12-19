using System.Globalization;
using System.Text;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>One content line: <c>NAME;PARAM=value:VALUE</c>, its name and parameter names upper-cased.</summary>
internal sealed record IcalProperty(string Name, IReadOnlyDictionary<string, string> Parameters, string Value)
{
    public string? Parameter(string name) => Parameters.TryGetValue(name, out var value) ? value : null;
}

/// <summary>A <c>BEGIN:X</c> ... <c>END:X</c> block with its properties and the blocks inside it.</summary>
internal sealed class IcalComponent(string name)
{
    public string Name { get; } = name;

    public List<IcalProperty> Properties { get; } = [];

    public List<IcalComponent> Children { get; } = [];

    public IcalProperty? First(string name) => Properties.FirstOrDefault(p => p.Name == name);

    public IEnumerable<IcalProperty> All(string name) => Properties.Where(p => p.Name == name);
}

/// <summary>
/// Reads RFC 5545 text into components: unfolds lines, splits each into name, parameters and value, and nests
/// <c>BEGIN</c>/<c>END</c> blocks. Forgiving where feeds commonly are (bare LF line ends, lower-case names, a missing
/// final <c>END</c>); lines it can't read are skipped. Bounded, so a hostile feed can't make it work forever.
/// </summary>
internal static class IcalReader
{
    public const int MaxComponents = 50_000;

    private const int MaxDepth = 8;

    /// <summary>The first <c>VCALENDAR</c> in <paramref name="text"/>, or null when there is none.</summary>
    public static IcalComponent? Parse(string text)
    {
        var stack = new Stack<IcalComponent>();
        IcalComponent? calendar = null;
        var components = 0;
        foreach (var line in Unfold(text))
        {
            if (Line(line) is not { } property)
            {
                continue;
            }

            if (property.Name == "BEGIN")
            {
                var name = property.Value.Trim().ToUpperInvariant();
                if (stack.Count == 0 && (calendar is not null || name != "VCALENDAR"))
                {
                    continue;
                }

                if (++components > MaxComponents || stack.Count >= MaxDepth)
                {
                    break;
                }

                var component = new IcalComponent(name);
                if (stack.TryPeek(out var parent))
                {
                    parent.Children.Add(component);
                }
                else
                {
                    calendar = component;
                }

                stack.Push(component);
            }
            else if (property.Name == "END")
            {
                var name = property.Value.Trim().ToUpperInvariant();
                // An END that closes an outer block closes the unfinished ones inside it too.
                if (stack.Any(c => c.Name == name))
                {
                    while (stack.Pop().Name != name)
                    {
                    }
                }
            }
            else if (stack.TryPeek(out var current))
            {
                current.Properties.Add(property);
            }
        }

        return calendar;
    }

    /// <summary>Lines with their continuations joined (a line starting with a space or tab continues the one before).</summary>
    internal static IEnumerable<string> Unfold(string text)
    {
        var current = new StringBuilder();
        var started = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (started && line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                current.Append(line, 1, line.Length - 1);
                continue;
            }

            if (started)
            {
                yield return current.ToString();
            }

            current.Clear().Append(line);
            started = true;
        }

        if (started)
        {
            yield return current.ToString();
        }
    }

    /// <summary>One unfolded line, or null when it has no name or no value part.</summary>
    internal static IcalProperty? Line(string line)
    {
        var i = 0;
        while (i < line.Length && line[i] != ';' && line[i] != ':')
        {
            i++;
        }

        if (i == 0 || i >= line.Length)
        {
            return null;
        }

        var name = line[..i].Trim().ToUpperInvariant();
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        while (i < line.Length && line[i] == ';')
        {
            var start = ++i;
            while (i < line.Length && line[i] != '=' && line[i] != ';' && line[i] != ':')
            {
                i++;
            }

            var key = line[start..i].Trim().ToUpperInvariant();
            var value = new StringBuilder();
            if (i < line.Length && line[i] == '=')
            {
                i++;
                var quoted = false;
                while (i < line.Length && (quoted || (line[i] != ';' && line[i] != ':')))
                {
                    if (line[i] == '"')
                    {
                        quoted = !quoted;
                    }
                    else
                    {
                        value.Append(line[i]);
                    }

                    i++;
                }
            }

            if (key.Length > 0)
            {
                parameters[key] = value.ToString();
            }
        }

        return i < line.Length && line[i] == ':' ? new IcalProperty(name, parameters, line[(i + 1)..]) : null;
    }

    /// <summary>A TEXT value: <c>\n</c>, <c>\,</c>, <c>\;</c> and <c>\\</c> unescaped (a line break becomes a space), control characters dropped.</summary>
    public static string Text(string value)
    {
        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                text.Append(next is 'n' or 'N' ? ' ' : next);
            }
            else
            {
                text.Append(char.IsControl(c) ? ' ' : c);
            }
        }

        return text.ToString().Trim();
    }

    /// <summary>
    /// A DURATION value (<c>P1D</c>, <c>PT1H30M</c>, <c>-PT15M</c>, <c>P2W</c>), or null when it can't be read. Days
    /// and weeks are nominal and kept apart from the exact hours, minutes and seconds, so a <c>P1D</c> event keeps its
    /// time of day across a clock change (RFC 5545 §3.3.6).
    /// </summary>
    public static IcalDuration? Duration(string? value)
    {
        var text = value?.Trim().ToUpperInvariant() ?? string.Empty;
        var negative = text.StartsWith('-');
        text = text.TrimStart('+', '-');
        if (!text.StartsWith('P') || text.Length < 3)
        {
            return null;
        }

        var days = 0L;
        var exact = TimeSpan.Zero;
        var number = 0L;
        var digits = false;
        var time = false;
        foreach (var c in text[1..])
        {
            if (char.IsAsciiDigit(c))
            {
                number = Math.Min(number * 10 + (c - '0'), 100_000);
                digits = true;
                continue;
            }

            if (c == 'T' && !time && !digits)
            {
                time = true;
                continue;
            }

            if (!digits)
            {
                return null;
            }

            switch (c, time)
            {
                case ('W', false):
                    days += number * 7;
                    break;
                case ('D', false):
                    days += number;
                    break;
                case ('H', true):
                    exact += TimeSpan.FromHours(number);
                    break;
                case ('M', true):
                    exact += TimeSpan.FromMinutes(number);
                    break;
                case ('S', true):
                    exact += TimeSpan.FromSeconds(number);
                    break;
                default:
                    return null;
            }

            (number, digits) = (0, false);
        }

        var whole = (int)Math.Min(days, 100_000);
        return digits ? null : negative ? new IcalDuration(-whole, -exact) : new IcalDuration(whole, exact);
    }

    /// <summary>A DATE (<c>20261218</c>) or DATE-TIME (<c>20261218T190000</c>, <c>...Z</c>; seconds optional) value.</summary>
    public static IcalTime? Time(string? value, string? tzid, bool dateOnly)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length < 8 || !DateOnly.TryParseExact(text[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return null;
        }

        if (text.Length == 8)
        {
            return new IcalTime(date.ToDateTime(TimeOnly.MinValue), IcalTimeKind.Date, null);
        }

        if (text[8] is not ('T' or 't'))
        {
            return null;
        }

        var utc = text.EndsWith('Z') || text.EndsWith('z');
        var clock = utc ? text[9..^1] : text[9..];
        if (!TimeOnly.TryParseExact(clock, ["HHmmss", "HHmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            return null;
        }

        var local = date.ToDateTime(at);
        return dateOnly ? new IcalTime(local.Date, IcalTimeKind.Date, null)
            : utc ? new IcalTime(local, IcalTimeKind.Utc, null)
            : new IcalTime(local, IcalTimeKind.Local, string.IsNullOrWhiteSpace(tzid) ? null : tzid.Trim());
    }

    /// <summary>A DTSTART-like property's value: a date when <c>VALUE=DATE</c> or when only a date is given.</summary>
    public static IcalTime? Time(IcalProperty? property) =>
        property is null ? null : Time(property.Value, property.Parameter("TZID"), IsDateValue(property));

    /// <summary>All values of list properties such as EXDATE and RDATE (comma separated, possibly repeated).</summary>
    public static IEnumerable<IcalTime> Times(IEnumerable<IcalProperty> properties) =>
        properties.SelectMany(property => Values(property.Value)
            .Select(value => Time(value, property.Parameter("TZID"), IsDateValue(property)))
            .OfType<IcalTime>());

    /// <summary>A comma list's entries one at a time, so a caller taking the first few never splits a huge list.</summary>
    private static IEnumerable<string> Values(string list)
    {
        for (var start = 0; start <= list.Length;)
        {
            var comma = list.IndexOf(',', start);
            var end = comma < 0 ? list.Length : comma;
            yield return list[start..end];
            start = end + 1;
        }
    }

    private static bool IsDateValue(IcalProperty property) =>
        string.Equals(property.Parameter("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A DURATION: nominal <see cref="Days"/> (calendar days, weeks counted as seven) and an <see cref="Exact"/> part.</summary>
internal readonly record struct IcalDuration(int Days, TimeSpan Exact)
{
    /// <summary>Its length when the days are all 24 hours.</summary>
    public TimeSpan Nominal => TimeSpan.FromDays(Days) + Exact;
}

internal enum IcalTimeKind
{
    /// <summary>A whole day.</summary>
    Date,

    /// <summary>A UTC moment (<c>Z</c>).</summary>
    Utc,

    /// <summary>A wall-clock time in <see cref="IcalTime.TzId"/>'s zone, or floating (the calendar's or HomePort's zone) without one.</summary>
    Local,
}

/// <summary>A DATE or DATE-TIME value as written: <see cref="Value"/> is the date (midnight), the UTC time or the wall-clock time.</summary>
internal sealed record IcalTime(DateTime Value, IcalTimeKind Kind, string? TzId)
{
    public bool IsDate => Kind == IcalTimeKind.Date;
}
