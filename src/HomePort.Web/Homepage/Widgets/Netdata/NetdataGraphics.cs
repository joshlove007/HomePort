using System.Globalization;

namespace HomePort.Web.Homepage.Widgets.Netdata;

/// <summary>
/// The SVG geometry of a chart, computed on the server so the browser needs no chart library: homepage.js only sets the
/// <c>d</c> and <c>points</c> attributes of paths already in the card's markup. Coordinates match the markup's view boxes.
/// </summary>
internal static class NetdataGraphics
{
    /// <summary>The half-circle gauge's arc up to <paramref name="fraction"/> (0 to 1) in a <c>0 0 100 60</c> box; empty at 0.</summary>
    public static string Gauge(double fraction)
    {
        var f = Clamp(fraction);
        if (f <= 0)
        {
            return string.Empty;
        }

        // From the left end (10, 52) clockwise over the top: angle π at 0, 0 at 1.
        var angle = Math.PI * (1 - f);
        return $"M 10 52 A 40 40 0 0 1 {N(50 + (40 * Math.Cos(angle)))} {N(52 - (40 * Math.Sin(angle)))}";
    }

    /// <summary>The ring's arc up to <paramref name="fraction"/> in a <c>0 0 100 100</c> box, clockwise from the top; empty at 0.</summary>
    public static string Ring(double fraction)
    {
        // A full circle can't be one arc (start and end would be the same point), so it stops just short.
        var f = Math.Min(Clamp(fraction), 0.9999);
        if (f <= 0)
        {
            return string.Empty;
        }

        var angle = 2 * Math.PI * f;
        return $"M 50 10 A 40 40 0 {(f > 0.5 ? 1 : 0)} 1 {N(50 + (40 * Math.Sin(angle)))} {N(50 - (40 * Math.Cos(angle)))}";
    }

    /// <summary>
    /// A path through <paramref name="oldestFirst"/> in a <c>0 0 100 40</c> box, scaled from 0 to <paramref name="max"/>.
    /// Points stay at their place in time: a point without data (null) breaks the line, and a point alone between two
    /// such gaps is drawn as a dot (a zero-length segment the round line cap shows).
    /// </summary>
    public static string Line(IReadOnlyList<double?> oldestFirst, double max)
    {
        if (oldestFirst.Count == 0)
        {
            return string.Empty;
        }

        var top = max > 0 && double.IsFinite(max) ? max : 1;
        IReadOnlyList<double?> points = oldestFirst.Count == 1 ? [oldestFirst[0], oldestFirst[0]] : oldestFirst;
        var runs = new List<List<string>>();
        List<string>? run = null;
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i] is not { } value)
            {
                run = null;
                continue;
            }

            if (run is null)
            {
                runs.Add(run = []);
            }

            run.Add($"{N(100.0 * i / (points.Count - 1))},{N(38 - (36 * Clamp(value / top)))}");
        }

        return string.Join(' ', runs.Select(segment => $"M {segment[0]} L {string.Join(" L ", segment.Count == 1 ? segment : segment.Skip(1))}"));
    }

    private static double Clamp(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    private static string N(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
}
