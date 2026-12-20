using System.Globalization;

namespace HomePort.Web.Announcements;

/// <summary>
/// The editor's Starts and Ends as the text a <c>datetime-local</c> input holds (<c>2026-12-31T22:00</c>, in the
/// viewer's time zone), to and from the UTC times an <see cref="HomePort.Data.Announcement"/> stores.
/// </summary>
internal static class AnnouncementTimes
{
    private const string InputFormat = "yyyy-MM-dd'T'HH:mm";

    // Minutes, or seconds when the browser adds them; nothing looser, so a culture can't change what a date means.
    private static readonly string[] Formats = [InputFormat, "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFF"];

    public static string Format(DateTime? utc, TimeZoneInfo zone) => utc is { } value
        ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(value, DateTimeKind.Utc), zone).ToString(InputFormat, CultureInfo.InvariantCulture)
        : string.Empty;

    /// <summary>
    /// Reads what the input holds: null (empty, so "at once" or "no end") or the time in UTC. Returns why it can't be
    /// read, or null when it can.
    /// </summary>
    public static string? TryParse(string? text, TimeZoneInfo zone, out DateTime? utc)
    {
        utc = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (!DateTime.TryParseExact(text.Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return "Enter a date and a time, or leave it empty.";
        }

        if (zone.IsInvalidTime(local))
        {
            return "That time doesn't exist in your time zone (the clocks change then). Choose another.";
        }

        utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
        return null;
    }
}
