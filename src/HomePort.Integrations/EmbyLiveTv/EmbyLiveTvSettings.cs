namespace HomePort.Integrations.EmbyLiveTv;

/// <summary>
/// The Emby Live TV card's settings, section <c>homepage.embylivetvtracker</c> (docs/import.md). It reads the Emby
/// server and API key of the Emby widget (<c>homepage.emby</c>), as Organizr's item uses <c>embyURL</c> and
/// <c>embyToken</c>, so it has no connection of its own.
/// </summary>
public sealed class EmbyLiveTvSettings
{
    public const string Section = "homepage.embylivetvtracker";

    public const int MaxListItems = 50;

    /// <summary>How many days of scheduled recordings to list (<c>homepageEmbyLiveTVTrackerDaysShown</c>).</summary>
    public int DaysShown { get; set; } = 7;

    /// <summary>Titles only, without channel, time and duration lines.</summary>
    public bool CompactView { get; set; }

    public bool ShowDuration { get; set; } = true;

    /// <summary>Show the episode title and whether a recording belongs to a series recording.</summary>
    public bool ShowSeriesInfo { get; set; } = true;

    /// <summary>Organizr's <c>homepageEmbyLiveTVTrackerShowUserInfo</c>; kept, but Emby's Live TV answers name no user to show.</summary>
    public bool ShowUserInfo { get; set; }

    /// <summary>The most recordings in progress and scheduled ones listed.</summary>
    public int MaxItems { get; set; } = 10;

    public bool ShowCompleted { get; set; } = true;

    public int MaxCompletedItems { get; set; } = 5;

    public int RefreshMs { get; set; } = 60_000;
}
