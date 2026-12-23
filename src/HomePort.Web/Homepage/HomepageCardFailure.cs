namespace HomePort.Web.Homepage;

/// <summary>
/// Why a card that answered 200 has nothing to show: the value of the <c>failure</c> field in a widget's JSON (absent or
/// null when it's fine; a card that shows some data with a note, like one of two servers down, has none). homepage.js
/// turns it into the card's problem panel in its own words, never the widget's text, and decides whether to retry.
/// A card made of several sources (the calendar) may add <c>failureNames</c>, the names HomePort gives the ones that
/// failed (an app's name, an admin's label; never an address, a key or anything an app said): the panel then says
/// "Sonarr and Holidays didn't answer." instead of naming the card. A card whose own fields explain the problem in
/// HomePort's words (SHIP's setup steps) adds <c>failureExplained: true</c>: it still counts as failed (status dot,
/// widget health), but shows those fields instead of the panel and keeps refreshing on its own interval, since some of
/// them stay live (SHIP's broker line).
/// </summary>
internal static class HomepageCardFailure
{
    /// <summary>The app refused the key, token or password saved in HomePort. Someone has to fix the settings: no automatic retry.</summary>
    public const string Credentials = "credentials";

    /// <summary>The widget's settings can't work as they are (an invalid URL, a key missing for a server). No automatic retry.</summary>
    public const string Settings = "settings";

    /// <summary>The app answered but can't give its data right now (a web UI not connected to its daemon). Retried later.</summary>
    public const string Unavailable = "unavailable";
}
