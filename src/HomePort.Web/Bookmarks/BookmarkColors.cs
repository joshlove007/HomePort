using System.Globalization;

namespace HomePort.Web.Bookmarks;

/// <summary>
/// The colours of one bookmark (docs/spec/homepage.md, Bookmarks): its text colour and a left-to-right gradient made
/// from its background colour, darker on the left (about -30%), the colour itself at 70%, lighter on the right (about
/// +10%), with a border about 30% lighter. Every value is a <c>#rrggbb</c> string, safe to put in a style attribute.
/// </summary>
public sealed record BookmarkColors(string Text, string Left, string Base, string Right, string Border)
{
    /// <summary>Used when a stored colour isn't a valid hex colour (imported data, for example).</summary>
    public const string FallbackBackground = "#0d9488";

    public const string FallbackText = "#ffffff";

    public static BookmarkColors From(string? background, string? text)
    {
        var (r, g, b) = Parse(background) ?? Parse(FallbackBackground)!.Value;
        var (tr, tg, tb) = Parse(text) ?? Parse(FallbackText)!.Value;
        return new BookmarkColors(
            Hex(tr, tg, tb),
            Hex(Darken(r), Darken(g), Darken(b)),
            Hex(r, g, b),
            Hex(Lighten(r, .1), Lighten(g, .1), Lighten(b, .1)),
            Hex(Lighten(r, .3), Lighten(g, .3), Lighten(b, .3)));
    }

    /// <summary>The CSS background for these colours.</summary>
    public string Gradient => $"linear-gradient(90deg, {Left} 0%, {Base} 70%, {Right} 100%)";

    /// <summary>The custom properties bookmarks.css reads, for a style attribute.</summary>
    public string Style => $"--bm-text:{Text};--bm-left:{Left};--bm-base:{Base};--bm-right:{Right};--bm-border:{Border}";

    /// <summary><c>#RGB</c> or <c>#RRGGBB</c>, as the spec allows for bookmark colours.</summary>
    public static bool IsHexColor(string? value) => Parse(value) is not null;

    private static (int R, int G, int B)? Parse(string? value)
    {
        value = value?.Trim();
        if (value is not { Length: 4 or 7 } || value[0] != '#' || !value.Skip(1).All(char.IsAsciiHexDigit))
        {
            return null;
        }

        if (value.Length == 4)
        {
            // #abc is #aabbcc.
            value = $"#{value[1]}{value[1]}{value[2]}{value[2]}{value[3]}{value[3]}";
        }

        return (Channel(value, 1), Channel(value, 3), Channel(value, 5));
    }

    private static int Channel(string hex, int start) => int.Parse(hex.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static int Darken(int channel) => (int)Math.Round(channel * .7);

    private static int Lighten(int channel, double amount) => (int)Math.Round(channel + ((255 - channel) * amount));

    private static string Hex(int r, int g, int b) => string.Create(CultureInfo.InvariantCulture, $"#{r:x2}{g:x2}{b:x2}");
}
