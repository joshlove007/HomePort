using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Upcoming;

/// <summary>
/// A calendar source besides Sonarr, Radarr and Lidarr (which the merged calendar reads through <c>ArrSource</c>):
/// CouchPotato, SickRage and Trakt so far. Each widget registers one in its <c>AddServices</c>; a merged calendar asks
/// <c>services.GetServices&lt;CalendarFeed&gt;()</c>, runs each feed's own card gate
/// (<c>HomepageGate.CheckAsync(http, widgets.Find(feed.Type), callerGroupId)</c>) and calls <see cref="ReadAsync"/>
/// with the context that gate gave, so a feed only ever reads what its own settings and group allow. The events are in
/// the feed's own window (Trakt has its own); a calendar with another window trims them with
/// <see cref="CalendarWindow.Contains"/>. Reads are shared and cached per app, so that costs the apps nothing extra.
/// </summary>
/// <param name="Type">The widget type whose gate guards the feed (<c>couchpotato</c>, <c>sickrage</c>, <c>trakt</c>).</param>
/// <param name="Label">The app's name, for a legend or "couldn't be read" line.</param>
/// <param name="ReadAsync">The events, with each server's outcome, as <c>ArrSource.CalendarAsync</c> gives them.</param>
internal sealed record CalendarFeed(string Type, string Label, Func<HomepageWidgetContext, Task<ArrResult<CalendarEvent>>> ReadAsync);
