using System.Globalization;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Upcoming;

/// <summary>What an upcoming card calls itself and says when nothing could be read.</summary>
/// <param name="Title">The card's title: the app's name.</param>
/// <param name="Items">What the calendar holds, in words ("movies", "episodes and movies").</param>
/// <param name="Refused">The line for a refused key or account.</param>
/// <param name="NotConfigured">The line for a server listed without a key.</param>
/// <param name="Unit">What one server is called in "1 of 2 ... couldn't be read".</param>
internal sealed record UpcomingText(string Title, string Items, string Refused, string NotConfigured, string Unit);

/// <summary>
/// The JSON of an upcoming card (CouchPotato, SickRage, Trakt), the same shape as the Sonarr card's: today's and later
/// events by day in HomePort's time zone, with no URLs, keys or app ids. <c>UpcomingMarkup</c> lays it out.
/// </summary>
internal static class UpcomingCard
{
    /// <summary>
    /// The card. When nothing could be read it says why with a <c>failure</c> (a refused key, a server without one) or
    /// throws <see cref="HttpRequestException"/>, the card's usual "couldn't be reached".
    /// </summary>
    public static object Build(UpcomingText text, CalendarWindow window, ArrResult<CalendarEvent> result)
    {
        if (!result.AnyOk)
        {
            return result.Failure switch
            {
                ArrOutcome.Rejected => Failed(text, HomepageCardFailure.Credentials, text.Refused),
                ArrOutcome.NotConfigured => Failed(text, HomepageCardFailure.Settings, text.NotConfigured),
                _ => throw new HttpRequestException($"No {text.Title} server could be read."),
            };
        }

        var zone = window.Zone;
        var upcoming = result.Items.Where(e => e.Day(zone) >= window.Today).ToList();
        var days = upcoming
            .Take(ArrCards.MaxCardEvents)
            .GroupBy(e => e.Day(zone))
            .Select(day => new
            {
                label = ArrCards.DayLabel(day.Key, window.Today),
                events = day.Select(e => new
                {
                    title = e.Title,
                    subtitle = e.Subtitle,
                    time = e.AllDay ? null : TimeZoneInfo.ConvertTime(e.StartsAt(zone), zone).ToString("HH:mm", CultureInfo.InvariantCulture),
                    downloaded = e.HasFile,
                    unmonitored = !e.Monitored,
                }).ToList(),
            })
            .ToList();
        var hidden = upcoming.Count - ArrCards.MaxCardEvents;
        var ahead = window.Last.DayNumber - window.Today.DayNumber;
        return new
        {
            title = text.Title,
            problem = result.Failed > 0 ? $"{result.Failed} of {result.Servers.Count} {text.Unit} couldn't be read." : null,
            days,
            empty = upcoming.Count == 0,
            emptyText = $"No {text.Items} in the next {ahead} day{(ahead == 1 ? string.Empty : "s")}.",
            more = hidden > 0 ? $"and {hidden} more" : null,
        };
    }

    private static object Failed(UpcomingText text, string failure, string problem) =>
        new { title = text.Title, failure, problem, days = Array.Empty<object>() };
}
