using System.Text.Json.Serialization;

namespace HomePort.Web.Homepage.Widgets.CustomHtml;

/// <summary>
/// One custom HTML block's settings, section <c>homepage.customhtml01</c> to <c>homepage.customhtml08</c>. Only
/// <see cref="Html"/> comes from Organizr (<c>customHTML01</c>...); the rest is HomePort's own, because HomePort shows the
/// block in an isolated frame instead of pasting it into the page (see <see cref="CustomHtmlFrame"/>).
/// </summary>
public sealed class CustomHtmlSettings
{
    public const int Blocks = 8;

    public const int MaxHtmlLength = 100_000;

    public const int MaxTitleLength = 100;

    public const int MinHeight = 40;

    public const int MaxHeight = 2000;

    public string Html { get; set; } = string.Empty;

    /// <summary>The card's title; empty shows "Custom HTML n".</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Let the block's own scripts run (still in the isolated frame, never in HomePort's pages). Off by default.</summary>
    public bool AllowScripts { get; set; }

    /// <summary>The most the frame grows to, in pixels: the card fits its content, up to this height.</summary>
    public int Height { get; set; } = 240;

    /// <summary>
    /// How often the card asks for the block again, in milliseconds (the widget's refresh setting, <c>refreshMs</c>);
    /// null is the widget's default, loading it once. Kept here so saving the block never drops it.
    /// </summary>
    public int? RefreshMs { get; set; }

    public static string TypeFor(int block) => $"customhtml{block:00}";

    public static string SectionFor(int block) => "homepage." + TypeFor(block);

    /// <summary>Organizr's config key for the block's HTML, <c>customHTML01</c>.</summary>
    public static string KeyFor(int block) => $"customHTML{block:00}";

    /// <summary>The block number of a widget type (<c>customhtml03</c> is 3), or null.</summary>
    public static int? BlockOf(string? type) =>
        type is { Length: 12 } && type.StartsWith("customhtml", StringComparison.Ordinal) &&
        int.TryParse(type.AsSpan(10), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var block) &&
        block is >= 1 and <= Blocks
            ? block
            : null;

    [JsonIgnore]
    public int EffectiveHeight => Math.Clamp(Height, MinHeight, MaxHeight);
}
