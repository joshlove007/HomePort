using System.Globalization;
using System.Text;

namespace HomePort.Integrations.UptimeKuma;

/// <summary>One sample line of the Prometheus text format: <c>name{label="value",...} value [timestamp]</c>.</summary>
public sealed record PrometheusSample(string Name, IReadOnlyDictionary<string, string> Labels, double Value);

/// <summary>
/// A small parser for the Prometheus text exposition format (version 0.0.4), from its public specification. It reads
/// untrusted input: lines it doesn't understand are skipped, never thrown about, and every label is bounded.
/// </summary>
public static class PrometheusText
{
    public const int MaxLabels = 32;

    public const int MaxLabelValueLength = 2048;

    /// <summary>
    /// The samples of the metrics in <paramref name="names"/>, at most <paramref name="maxSamples"/>, in the order they
    /// appear; <paramref name="validLines"/> counts every sample line that could be read, of any metric, so a caller can
    /// tell an empty exporter from something that isn't one.
    /// </summary>
    public static List<PrometheusSample> Parse(string text, IReadOnlySet<string> names, int maxSamples, out int validLines)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(names);
        var samples = new List<PrometheusSample>();
        validLines = 0;
        foreach (var range in text.AsSpan().Split('\n'))
        {
            if (ParseLine(text.AsSpan()[range]) is not { } sample)
            {
                continue;
            }

            validLines++;
            if (samples.Count < maxSamples && names.Contains(sample.Name))
            {
                samples.Add(sample);
            }
        }

        return samples;
    }

    /// <summary>One line as a sample, or null for comments, blank lines and anything malformed.</summary>
    internal static PrometheusSample? ParseLine(ReadOnlySpan<char> line)
    {
        line = line.Trim(" \t\r");
        if (line.IsEmpty || line[0] == '#')
        {
            return null;
        }

        var i = 0;
        while (i < line.Length && IsNameChar(line[i], first: i == 0, colonAllowed: true))
        {
            i++;
        }

        if (i == 0)
        {
            return null;
        }

        var name = line[..i].ToString();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        // Blanks may separate any two tokens (the format only requires them where tokens would otherwise merge).
        SkipSpaces(line, ref i);
        if (i < line.Length && line[i] == '{' && !ReadLabels(line, ref i, labels))
        {
            return null;
        }

        SkipSpaces(line, ref i);
        var start = i;
        while (i < line.Length && !IsSpace(line[i]))
        {
            i++;
        }

        return TryValue(line[start..i], out var value) ? new PrometheusSample(name, labels, value) : null;
    }

    /// <summary>Reads <c>{a="1",b="2"}</c> from <paramref name="i"/> (at the brace); false when it's malformed or too big.</summary>
    private static bool ReadLabels(ReadOnlySpan<char> line, ref int i, Dictionary<string, string> labels)
    {
        i++;
        var value = new StringBuilder();
        while (true)
        {
            SkipSpaces(line, ref i);
            if (i >= line.Length)
            {
                return false;
            }

            if (line[i] == '}')
            {
                i++;
                return true;
            }

            var start = i;
            while (i < line.Length && IsNameChar(line[i], first: i == start, colonAllowed: false))
            {
                i++;
            }

            if (i == start || labels.Count >= MaxLabels)
            {
                return false;
            }

            var label = line[start..i].ToString();
            SkipSpaces(line, ref i);
            if (i >= line.Length || line[i] != '=')
            {
                return false;
            }

            i++;
            SkipSpaces(line, ref i);
            if (i >= line.Length || line[i] != '"')
            {
                return false;
            }

            i++;
            if (!ReadQuoted(line, ref i, value))
            {
                return false;
            }

            // A repeated label isn't valid; the last one wins rather than failing the whole line.
            labels[label] = value.ToString();
            SkipSpaces(line, ref i);
            if (i < line.Length && line[i] == ',')
            {
                i++;
            }
            else if (i >= line.Length || line[i] != '}')
            {
                return false;
            }
        }
    }

    /// <summary>A label value after its opening quote, with <c>\\</c>, <c>\"</c> and <c>\n</c> unescaped; false when unterminated or too long.</summary>
    private static bool ReadQuoted(ReadOnlySpan<char> line, ref int i, StringBuilder value)
    {
        value.Clear();
        while (i < line.Length && value.Length <= MaxLabelValueLength)
        {
            var c = line[i];
            if (c == '"')
            {
                i++;
                return true;
            }

            if (c == '\\')
            {
                if (i + 1 >= line.Length)
                {
                    return false;
                }

                value.Append(line[i + 1] == 'n' ? '\n' : line[i + 1]);
                i += 2;
                continue;
            }

            value.Append(c);
            i++;
        }

        return false;
    }

    private static bool TryValue(ReadOnlySpan<char> text, out double value)
    {
        switch (text)
        {
            case "NaN":
                value = double.NaN;
                return true;
            case "+Inf" or "Inf":
                value = double.PositiveInfinity;
                return true;
            case "-Inf":
                value = double.NegativeInfinity;
                return true;
            default:
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
    }

    private static bool IsNameChar(char c, bool first, bool colonAllowed) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_' || (colonAllowed && c == ':') || (!first && c is >= '0' and <= '9');

    private static bool IsSpace(char c) => c is ' ' or '\t';

    private static void SkipSpaces(ReadOnlySpan<char> line, ref int i)
    {
        while (i < line.Length && IsSpace(line[i]))
        {
            i++;
        }
    }
}
