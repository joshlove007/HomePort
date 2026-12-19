using System.Text.Json.Serialization;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>HomePort's own YouTube search settings, section <c>homepage.misc</c> (Organizr has none; its key is a secret).</summary>
public sealed class YouTubeSettings
{
    public const string Section = "homepage.misc";

    /// <summary>A little under the free quota of about a hundred searches, so other uses of the key still work.</summary>
    public const int DefaultDailySearches = 90;

    public const int MaxDailySearches = 100_000;

    /// <summary>Searches that may reach YouTube in 24 hours, everyone together.</summary>
    public int DailySearches { get; set; } = DefaultDailySearches;

    [JsonIgnore]
    public int EffectiveDailySearches => Math.Clamp(DailySearches, 0, MaxDailySearches);
}
