using System.Globalization;

namespace HomePort.Web.Announcements;

/// <summary>
/// What a Starts or Ends field holds: the time in UTC (null for empty), why it can't be used, and, for a local time
/// that happens twice (the hour the clocks go back), the two offsets it could mean and the one chosen.
/// </summary>
internal sealed record AnnouncementTime(DateTime? Utc, string? Error, IReadOnlyList<TimeSpan> Choices, TimeSpan? Offset);

/// <summary>
/// The editor's Starts and Ends as the text a <c>datetime-local</c> input holds (<c>2026-12-31T22:00</c>, in the
/// viewer's time zone), to and from the UTC times an <see cref="HomePort.Data.Announcement"/> stores.
/// </summary>
internal static class AnnouncementTimes
{
    public const string Twice = "That time happens twice here (the clocks go back). Choose which one below.";

    private const string InputFormat = "yyyy-MM-dd'T'HH:mm";

    // Minutes, or seconds when the browser adds them; nothing looser, so a culture can't change what a date means.
    private static readonly string[] Formats = [InputFormat, "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFF"];

    /// <summary>The input's text for a stored time. It has no offset, so in the repeated hour two times share one text.</summary>
    public static string Format(DateTime? utc, TimeZoneInfo zone) => utc is { } value
        ? Local(value, zone).ToString(InputFormat, CultureInfo.InvariantCulture)
        : string.Empty;

    /// <summary>
    /// Reads a field. Text unchanged from <paramref name="original"/> (the stored time the editor opened with) keeps
    /// that exact time, so saving only the title never moves it, unless the admin explicitly chose the other occurrence
    /// of a time that happens twice. A time that happens twice uses <paramref name="offset"/> (the admin's choice), else
    /// the original's offset when the original was in that same repeated hour, else it's an error until the admin chooses.
    /// </summary>
    public static AnnouncementTime Read(string? text, TimeZoneInfo zone, TimeSpan? offset = null, DateTime? original = null)
    {
        var error = TryParse(text, zone, out var parsed, out var choices);
        if (original is { } kept && string.Equals(text?.Trim(), Format(kept, zone), StringComparison.Ordinal))
        {
            var keptOffset = zone.GetUtcOffset(DateTime.SpecifyKind(kept, DateTimeKind.Utc));
            if (choices.Count == 0)
            {
                return new(kept, null, [], null);
            }

            // The other occurrence is the same wall time an offset away: shift the stored instant, seconds and all.
            return offset is { } other && other != keptOffset && choices.Contains(other)
                ? new(DateTime.SpecifyKind(kept + (keptOffset - other), DateTimeKind.Utc), null, choices, other)
                : new(kept, null, choices, keptOffset);
        }

        if (error is not null || choices.Count == 0)
        {
            return new(parsed, error, choices, null);
        }

        var wall = parsed!.Value;
        var chosen = offset is { } picked && choices.Contains(picked) ? picked
            : original is { } before && SameRepeatedHour(zone, wall, choices, before) ? zone.GetUtcOffset(DateTime.SpecifyKind(before, DateTimeKind.Utc))
            : (TimeSpan?)null;
        return chosen is { } use
            ? new(DateTime.SpecifyKind(wall - use, DateTimeKind.Utc), null, choices, use)
            : new(null, Twice, choices, null);
    }

    // Whether the stored time falls in the same repeated hour as the wall time just typed (not merely one with the same
    // offsets, a year later): both repeat, with the same two offsets, and they're closer together than that hour is long.
    private static bool SameRepeatedHour(TimeZoneInfo zone, DateTime wall, IReadOnlyList<TimeSpan> choices, DateTime originalUtc)
    {
        var local = Local(originalUtc, zone);
        return zone.IsAmbiguousTime(local) &&
               Choices(zone, local).SequenceEqual(choices) &&
               (wall - local).Duration() < (choices[0] - choices[1]).Duration();
    }
    /// <summary>
    /// Reads what the input holds: null (empty, so "at once" or "no end") or the time in UTC. Returns why it can't be
    /// read, or null when it can. A time that happens twice can't be read this way: use <see cref="Read"/>.
    /// </summary>
    public static string? TryParse(string? text, TimeZoneInfo zone, out DateTime? utc)
    {
        var error = TryParse(text, zone, out var parsed, out var choices);
        utc = choices.Count > 0 ? null : parsed;
        return error ?? (choices.Count > 0 ? Twice : null);
    }

    // For a time that happens twice, utc holds the local wall time and choices its two offsets, first one first.
    private static string? TryParse(string? text, TimeZoneInfo zone, out DateTime? utc, out IReadOnlyList<TimeSpan> choices)
    {
        utc = null;
        choices = [];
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

        if (zone.IsAmbiguousTime(local))
        {
            utc = local;
            choices = Choices(zone, local);
            return null;
        }

        utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
        return null;
    }

    // The larger offset is the one before the clocks go back, so it comes first.
    private static TimeSpan[] Choices(TimeZoneInfo zone, DateTime local) => [.. zone.GetAmbiguousTimeOffsets(local).OrderDescending()];

    private static DateTime Local(DateTime utc, TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone), DateTimeKind.Unspecified);
}
