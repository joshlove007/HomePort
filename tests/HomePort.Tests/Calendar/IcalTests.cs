using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Calendar;

namespace HomePort.Tests.Calendar;

/// <summary>The iCal reader and its expansion (synthetic feeds only), and the small helpers around the calendar card.</summary>
public sealed class IcalTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static string Ics(params string[] lines) =>
        string.Join("\r\n", ["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//HomePort tests//EN", .. lines, "END:VCALENDAR"]) + "\r\n";

    private static string[] Event(string uid, string start, string? end = null, string summary = "Event", params string[] more) =>
        ["BEGIN:VEVENT", $"UID:{uid}", start, .. end is null ? Array.Empty<string>() : [end], $"SUMMARY:{summary}", .. more, "END:VEVENT"];

    private static DateOnly Day(string text) => DateOnly.Parse(text, CultureInfo.InvariantCulture);

    private static CalendarWindow Window(string first, string last, TimeZoneInfo? zone = null) =>
        new(Day(first), Day(first), Day(last), zone ?? TimeZoneInfo.Utc);

    private static List<CalendarEvent> Expand(string ics, CalendarWindow window) =>
        [.. IcalCalendar.Read(ics)!.Expand(0, window, CancellationToken.None).Events.OrderBy(e => e.StartsAt(window.Zone)).ThenBy(e => e.Title, StringComparer.Ordinal)];

    private static List<string> Starts(string ics, CalendarWindow window) => [.. Expand(ics, window).Select(e => e.Start)];

    private static string IdOf(string uid, string start) =>
        "ical-0-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{uid}|{start}")))[..16];

    [Fact]
    public void All_day_events_keep_their_dates_and_end_the_day_before_dtend()
    {
        var ics = Ics(
            [.. Event("a", "DTSTART;VALUE=DATE:20261218", "DTEND;VALUE=DATE:20261219", "Party"),
             .. Event("b", "DTSTART;VALUE=DATE:20261220", "DTEND;VALUE=DATE:20261223", "Trip"),
             .. Event("c", "DTSTART:20261224", null, "Bare date"),
             .. Event("d", "DTSTART;VALUE=DATE:20261212", "DTEND;VALUE=DATE:20261216", "Started before the window"),
             .. Event("e", "DTSTART;VALUE=DATE:20261201", "DTEND;VALUE=DATE:20261205", "Over before the window")]);

        var events = Expand(ics, Window("2026-12-15", "2026-12-31", NewYork));

        Assert.Equal(["2026-12-12", "2026-12-18", "2026-12-20", "2026-12-24"], events.Select(e => e.Start));
        Assert.All(events, e => Assert.True(e.AllDay));
        Assert.All(events, e => Assert.Equal(("ical", "event"), (e.Source, e.Kind)));
        Assert.Equal([null, "2026-12-23", null], events.Skip(1).Select(e => e.End));
        Assert.Equal(IdOf("b", "2026-12-20"), events[2].Id);
        var trip = CalendarCard.Days(events[2], new CalendarSettings(), Window("2026-12-15", "2026-12-31", NewYork));
        Assert.Equal((Day("2026-12-20"), Day("2026-12-22"), Day("2026-12-22"), (string?)null), (trip.Date, trip.LastDate, trip.EndDate, trip.Time));
    }

    [Fact]
    public void Times_in_utc_system_zones_a_feeds_own_zone_and_floating_become_utc()
    {
        string[] customZone =
        [
            "BEGIN:VTIMEZONE", "TZID:Custom Eastern",
            "BEGIN:STANDARD", "DTSTART:19701101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:19700308T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
            "END:VTIMEZONE",
        ];
        var ics = Ics(
            [.. customZone,
             .. Event("utc", "DTSTART:20261218T150000Z", "DTEND:20261218T160000Z"),
             .. Event("ny-winter", "DTSTART;TZID=America/New_York:20261218T100000"),
             .. Event("ny-summer", "DTSTART;TZID=America/New_York:20260718T100000"),
             .. Event("custom-winter", "DTSTART;TZID=\"Custom Eastern\":20261218T100000"),
             .. Event("custom-summer", "DTSTART;TZID=Custom Eastern:20260718T100000"),
             .. Event("mozilla", "DTSTART;TZID=/mozilla.org/20050126_1/Europe/Berlin:20261218T100000"),
             .. Event("unknown-zone", "DTSTART;TZID=Nowhere/Special:20261219T100000"),
             .. Event("floating", "DTSTART:20260720T100000")]);

        var events = Expand(ics, Window("2026-07-01", "2026-12-31")).ToDictionary(e => e.Id);

        Assert.Equal(
            new[]
            {
                IdOf("utc", "2026-12-18T15:00:00Z"), IdOf("ny-winter", "2026-12-18T15:00:00Z"), IdOf("ny-summer", "2026-07-18T14:00:00Z"),
                IdOf("custom-winter", "2026-12-18T15:00:00Z"), IdOf("custom-summer", "2026-07-18T14:00:00Z"), IdOf("mozilla", "2026-12-18T09:00:00Z"),
                IdOf("unknown-zone", "2026-12-19T10:00:00Z"), IdOf("floating", "2026-07-20T10:00:00Z"),
            }.Order(),
            events.Keys.Order());
        Assert.Equal("2026-12-18T16:00:00Z", events[IdOf("utc", "2026-12-18T15:00:00Z")].End);
    }

    [Fact]
    public void Floating_times_use_the_calendars_own_zone_when_it_names_one()
    {
        var ics = Ics(["X-WR-TIMEZONE:Europe/London", .. Event("f", "DTSTART:20260720T100000")]);

        Assert.Equal(["2026-07-20T09:00:00Z"], Starts(ics, Window("2026-07-01", "2026-07-31", NewYork)));
    }

    [Fact]
    public void Weekly_rules_with_days_and_count_keep_the_wall_clock_time_across_a_clock_change()
    {
        var ics = Ics(
            [.. Event("w", "DTSTART;TZID=America/New_York:20261019T100000", "DTEND;TZID=America/New_York:20261019T110000", "Standup",
                "RRULE:FREQ=WEEKLY;BYDAY=MO,WE;COUNT=6")]);

        // Daylight saving ends on 1 November 2026: 10:00 is 14:00 UTC before and 15:00 UTC after.
        Assert.Equal(
            ["2026-10-19T14:00:00Z", "2026-10-21T14:00:00Z", "2026-10-26T14:00:00Z", "2026-10-28T14:00:00Z", "2026-11-02T15:00:00Z", "2026-11-04T15:00:00Z"],
            Starts(ics, Window("2026-10-01", "2026-12-31", NewYork)));
    }

    [Fact]
    public void Monthly_yearly_and_daily_rules_with_until_interval_and_month_ends()
    {
        var ics = Ics(
            [.. Event("second-tuesday", "DTSTART:20260113T180000Z", null, "Club", "RRULE:FREQ=MONTHLY;BYDAY=2TU"),
             .. Event("month-end", "DTSTART;VALUE=DATE:20260131", null, "Rent", "RRULE:FREQ=MONTHLY;BYMONTHDAY=-1"),
             .. Event("birthday", "DTSTART;VALUE=DATE:19900105", null, "Birthday", "RRULE:FREQ=YEARLY"),
             .. Event("every-other", "DTSTART:20261214T080000Z", null, "Gym", "RRULE:FREQ=DAILY;INTERVAL=2;UNTIL=20261220T235959Z"),
             .. Event("thanksgiving", "DTSTART;VALUE=DATE:20201126", null, "Thanksgiving", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=4TH")]);
        var events = Expand(ics, Window("2026-11-01", "2027-01-31"));

        string[] Of(string title) => [.. events.Where(e => e.Title == title).Select(e => e.Start)];
        Assert.Equal(["2026-11-10T18:00:00Z", "2026-12-08T18:00:00Z", "2027-01-12T18:00:00Z"], Of("Club"));
        Assert.Equal(["2026-11-30", "2026-12-31", "2027-01-31"], Of("Rent"));
        Assert.Equal(["2027-01-05"], Of("Birthday"));
        Assert.Equal(["2026-12-14T08:00:00Z", "2026-12-16T08:00:00Z", "2026-12-18T08:00:00Z", "2026-12-20T08:00:00Z"], Of("Gym"));
        Assert.Equal(["2026-11-26"], Of("Thanksgiving"));
    }

    [Fact]
    public void Exdates_and_changed_or_cancelled_instances_replace_the_rules_own()
    {
        var ics = Ics(
            [.. Event("series", "DTSTART:20261201T090000Z", "DTEND:20261201T093000Z", "Daily", "RRULE:FREQ=DAILY;COUNT=5", "EXDATE:20261202T090000Z"),
             .. Event("series", "DTSTART:20261203T150000Z", "DTEND:20261203T153000Z", "Daily, moved", "RECURRENCE-ID:20261203T090000Z"),
             .. Event("series", "DTSTART:20261204T090000Z", null, "Daily", "RECURRENCE-ID:20261204T090000Z", "STATUS:CANCELLED"),
             .. Event("gone", "DTSTART:20261210T090000Z", null, "Cancelled", "STATUS:CANCELLED")]);

        var events = Expand(ics, Window("2026-12-01", "2026-12-31"));

        Assert.Equal(
            [("Daily", "2026-12-01T09:00:00Z"), ("Daily, moved", "2026-12-03T15:00:00Z"), ("Daily", "2026-12-05T09:00:00Z")],
            events.Select(e => (e.Title, e.Start)));
    }

    [Fact]
    public void A_rule_from_long_ago_is_expanded_only_around_the_window()
    {
        var ics = Ics([.. Event("old", "DTSTART:19900101T070000Z", null, "Since 1990", "RRULE:FREQ=DAILY")]);

        var (result, work) = Timed(ics, Window("2026-12-15", "2026-12-31"));
        var starts = result.Events.Select(e => e.Start).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(17, starts.Count);
        Assert.Equal("2026-12-15T07:00:00Z", starts[0]);
        // Walking every day since 1990 would cost tens of thousands of units.
        Assert.InRange(work.Used, 1, 1_000);
    }

    [Fact]
    public void Rules_it_doesnt_understand_show_the_first_occurrence_only()
    {
        var ics = Ics(
            [.. Event("setpos", "DTSTART:20261201T090000Z", null, "Last workday", "RRULE:FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1"),
             .. Event("hourly", "DTSTART:20261202T090000Z", null, "Hourly", "RRULE:FREQ=HOURLY"),
             .. Event("nonsense", "DTSTART:20261203T090000Z", null, "Nonsense", "RRULE:FREQ=SOMETIMES;COUNT=x")]);

        Assert.Equal(["2026-12-01T09:00:00Z", "2026-12-02T09:00:00Z", "2026-12-03T09:00:00Z"], Starts(ics, Window("2026-12-01", "2026-12-31")));
    }

    [Fact]
    public void Malformed_input_is_refused_or_skipped_line_by_line()
    {
        Assert.Null(IcalCalendar.Read("<html><body>Sign in</body></html>"));
        Assert.Null(IcalCalendar.Read(string.Empty));
        Assert.Null(IcalCalendar.Read("BEGIN:VEVENT\nDTSTART:20261201T090000Z\nEND:VEVENT"));

        // Bare LF line ends, a folded and escaped summary, lines without a colon, events without a usable start, a nested
        // alarm, a start at the very edge of the calendar, a private event and an event that never ends.
        var text = string.Join("\n",
            "BEGIN:VCALENDAR",
            "this line means nothing",
            "BEGIN:VEVENT", "UID:good", "DTSTART:20261201T090000Z", "SUMMARY:Line one\\, two\\nthree an",
            " d more", "LOCATION:Room \\;1", "BEGIN:VALARM", "SUMMARY:Alarm text", "END:VALARM", "END:VEVENT",
            "BEGIN:VEVENT", "UID:no-start", "SUMMARY:No start", "END:VEVENT",
            "BEGIN:VEVENT", "UID:bad-start", "DTSTART:2026-12-01", "END:VEVENT",
            "BEGIN:VEVENT", "UID:edge", "DTSTART;TZID=Europe/Berlin:00010101T000000", "SUMMARY:Before year one in UTC", "END:VEVENT",
            "BEGIN:VEVENT", "UID:private", "DTSTART:20261202T090000Z", "SUMMARY:Doctor", "LOCATION:Clinic", "CLASS:PRIVATE", "END:VEVENT",
            "BEGIN:VEVENT", "UID:unfinished", "DTSTART:20261203T090000Z", "SUMMARY:Unfinished");

        var events = Expand(text, Window("2026-12-01", "2026-12-31"));

        Assert.Equal(["Line one, two three and more", "Busy", "Unfinished"], events.Select(e => e.Title));
        Assert.Equal("Room ;1", events[0].Subtitle);
        Assert.Null(events[1].Subtitle);
    }

    [Fact]
    public void Durations_and_offsets_read_the_rfc_forms()
    {
        var ics = Ics([.. Event("d", "DTSTART:20261201T090000Z", null, "Long", "DURATION:P1DT2H30M")]);

        Assert.Equal("2026-12-02T11:30:00Z", Assert.Single(Expand(ics, Window("2026-12-01", "2026-12-31"))).End);
        Assert.Null(IcalReader.Duration("P1Y"));
        Assert.Equal(new IcalDuration(14, TimeSpan.Zero), IcalReader.Duration("P2W"));
        Assert.Equal(new IcalDuration(0, TimeSpan.FromMinutes(-15)), IcalReader.Duration("-PT15M"));
        Assert.Equal(new IcalDuration(1, TimeSpan.FromHours(2)), IcalReader.Duration("P1DT2H"));
        Assert.Equal(new TimeSpan(5, 30, 0), IcalZones.Offset("+0530"));
        Assert.Null(IcalZones.Offset("0530"));
    }

    [Theory]
    [InlineData("h(:mm)t", 19, 0, "7p")]
    [InlineData("h(:mm)t", 19, 30, "7:30p")]
    [InlineData("h(:mm)a", 0, 5, "12:05am")]
    [InlineData("h:mm A", 7, 0, "7:00 AM")]
    [InlineData("HH:mm", 19, 0, "19:00")]
    [InlineData("", 9, 0, "9a")]
    public void Times_follow_the_configured_format(string format, int hour, int minute, string expected) =>
        Assert.Equal(expected, CalendarTimeFormat.Format(new TimeOnly(hour, minute), format));

    [Theory]
    [InlineData("month", "month")]
    [InlineData("basicWeek", "week")]
    [InlineData("listWeek", "agenda")]
    [InlineData("agendaDay", "agenda")]
    [InlineData("", "month")]
    [InlineData("something", "month")]
    public void Organizrs_view_names_map_to_the_cards_views(string stored, string view) =>
        Assert.Equal(view, new CalendarSettings { DefaultView = stored }.View());

    [Fact]
    public void The_shared_window_has_one_set_of_defaults_and_the_palette_reads_in_both_themes()
    {
        var window = new HomePort.Integrations.Arr.CalendarWindowSettings();
        Assert.Equal((window.PastDays, window.FutureDays), (new CalendarSettings().PastDays, new CalendarSettings().FutureDays));

        // Non-text contrast (3:1) against the card surface and the page background, light and dark (app.css).
        string[] backgrounds = ["#ffffff", "#f6f8fb", "#111a2e", "#0b1220"];
        foreach (var (color, name) in CalendarColors.Palette)
        {
            foreach (var background in backgrounds)
            {
                Assert.True(Contrast(color, background) >= 3, $"{name} on {background}: {Contrast(color, background):0.00}");
            }
        }
    }

    [Fact]
    public void Feeds_pair_with_their_settings_by_place_and_addresses_are_read_safely()
    {
        var settings = new CalendarSettings
        {
            IcalFeeds = [new IcalFeedSettings { Name = "Family", Color = "#123456", GroupId = GroupLevels.User }, new IcalFeedSettings { Color = "red" }],
        };

        var feeds = settings.Feeds(CalendarSettings.Addresses("https://a.test/a.ics, ,https://c.test/c.ics"));

        Assert.Equal([(0, "Family", "#123456", GroupLevels.User), (2, "Calendar 3", CalendarColors.ForFeed(2), GroupLevels.Guest)],
            feeds.Select(f => (f.Index, f.Settings.Name, f.Settings.Color, f.Settings.GroupId)));
        Assert.True(IcalAddress.TryParse("webcal://cal.test/x.ics", out var address, out _));
        Assert.Equal("https://cal.test/x.ics", address.AbsoluteUri);
        Assert.True(IcalAddress.TryParse("https://user:p%40ss@cal.test/x.ics#frag", out address, out var basic));
        Assert.Equal(("https://cal.test/x.ics", Convert.ToBase64String(Encoding.UTF8.GetBytes("user:p@ss"))), (address.AbsoluteUri, basic));
        Assert.False(IcalAddress.TryParse("ftp://cal.test/x.ics", out _, out _));
        Assert.False(IcalAddress.TryParse("https://cal.test/a,b.ics", out _, out _));
        Assert.Equal("cal.test", IcalAddress.Host("https://cal.test/private/token123/basic.ics"));
    }

    private static string Many(int count, Func<int, IEnumerable<string>> lines, params string[] head) =>
        Ics([.. head, .. Enumerable.Range(0, count).SelectMany(lines)]);

    /// <summary>
    /// Expands with a budget of its own, so a test can check how much work the expansion did: the budget's units, not
    /// the clock, are the measure. The time limit is only a backstop against work the budget doesn't see running away
    /// (minutes rather than the milliseconds these take), far beyond anything a busy machine adds.
    /// </summary>
    private static (IcalExpansion Result, IcalBudget Work) Timed(string ics, CalendarWindow window)
    {
        var calendar = IcalCalendar.Read(ics)!;
        var budget = new IcalBudget(IcalBudget.PerFeed, TestContext.Current.CancellationToken);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = calendar.Expand(0, window, budget);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Runaway expansion: {watch.Elapsed} for {budget.Used} units");
        return (result, budget);
    }

    [Fact]
    public void Count_rules_from_long_ago_and_long_by_lists_cost_little()
    {
        const string allDays = "MO,TU,WE,TH,FR,SA,SU";
        var ics = Many(10_000, i => Event($"e{i}", "DTSTART:00010102T000000Z", null, "Ancient",
            (i % 3) switch
            {
                0 => $"RRULE:FREQ=WEEKLY;BYDAY={allDays};COUNT=2000000000",
                1 => $"RRULE:FREQ=YEARLY;BYDAY={allDays};COUNT=2000000000",
                _ => "RRULE:FREQ=WEEKLY;COUNT=2000000000;BYDAY=" + string.Join(",", Enumerable.Repeat("MO", 500)),
            }));

        var (result, work) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        // About one unit per event: none of the rules is walked from year 1 towards the window.
        Assert.InRange(work.Used, 1, 2 * 10_000);
        Assert.Empty(result.Events);

        // Repeats are dropped; more different entries than a rule can have make it unsupported.
        Assert.Single(IcalRule.Parse("FREQ=WEEKLY;BYDAY=" + string.Join(",", Enumerable.Repeat("MO", 1000))).ByDay);
        Assert.False(IcalRule.Parse("FREQ=MONTHLY;BYMONTHDAY=" + string.Join(",", Enumerable.Range(1, 31).Concat(Enumerable.Range(1, 31).Select(d => -d)))).Supported);

        // A COUNT rule that reaches the window cheaply is still expanded.
        var near = Ics([.. Event("n", "DTSTART:20200106T090000Z", null, "Near", "RRULE:FREQ=WEEKLY;COUNT=400")]);
        Assert.Equal(["2026-12-07T09:00:00Z", "2026-12-14T09:00:00Z", "2026-12-21T09:00:00Z", "2026-12-28T09:00:00Z"], Starts(near, Window("2026-12-01", "2026-12-31")));
    }

    [Fact]
    public void A_feed_that_needs_too_much_work_stops_at_its_budget_and_says_so()
    {
        var ics = Many(20_000, i => Event($"d{i}", "DTSTART:20260101T090000Z", null, $"Daily {i}", "RRULE:FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR,SA,SU"));

        var (result, work) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        // Cut short by one of its limits (the budget or the event cap), not left to run.
        Assert.True(work.Spent || result.Events.Count == IcalCalendar.MaxOccurrences, $"{work.Used} units, {result.Events.Count} events");
        Assert.InRange(result.Events.Count, 1, IcalCalendar.MaxOccurrences);
        Assert.True(result.Partial);

        // A normal feed isn't partial.
        Assert.False(Timed(Ics([.. Event("x", "DTSTART:20261201T090000Z", null, "One", "RRULE:FREQ=DAILY")]), Window("2026-12-01", "2026-12-31")).Result.Partial);
    }

    [Fact]
    public void A_feed_defined_zone_with_huge_lists_converts_cheaply()
    {
        var rdates = "RDATE:" + string.Join(",", Enumerable.Range(0, 65_000).Select(i => new DateTime(1900, 1, 1).AddHours(i * 7).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)));
        string[] observances =
        [
            .. Enumerable.Range(0, 150).SelectMany(i => new[]
            {
                // One part with 65,000 RDATEs (more would only make the test's own input huge), the rest with a couple.
                "BEGIN:STANDARD", $"DTSTART:{1900 + i}1101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500",
                i == 0 ? rdates : "RDATE:19000101T000000,19010101T000000", "END:STANDARD",
            }),
            "BEGIN:DAYLIGHT", "DTSTART:19700308T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
        ];
        var exdates = "EXDATE;TZID=Evil:" + string.Join(",", Enumerable.Range(0, 1000).Select(i => new DateTime(2020, 1, 1).AddDays(i).ToString("yyyyMMdd'T'090000", CultureInfo.InvariantCulture)));
        var ics = Ics(["BEGIN:VTIMEZONE", "TZID:Evil", .. observances, "END:VTIMEZONE",
            .. Enumerable.Range(0, 100).SelectMany(i => Event($"z{i}", "DTSTART;TZID=Evil:20261201T090000", null, $"Zoned {i}", "RRULE:FREQ=DAILY", exdates))]);

        var (result, work) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        // Every list converted within the feed's budget, with plenty to spare: the huge lists aren't walked per time.
        Assert.InRange(work.Used, 1, IcalBudget.PerFeed / 2);
        Assert.Contains(result.Events, e => e.Start == "2026-12-01T14:00:00Z");
    }

    [Fact]
    public void Exdates_spread_over_centuries_in_a_feeds_own_zone_cost_little()
    {
        string[] observances =
        [
            .. Enumerable.Range(0, 100).SelectMany(i => new[]
            {
                "BEGIN:STANDARD", $"DTSTART:{1000 + i}1101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500",
                "RDATE:" + string.Join(",", Enumerable.Range(0, 100).Select(d => new DateTime(1000 + i * 10 + d, 6, 1).ToString("yyyyMMdd'T'020000", CultureInfo.InvariantCulture))),
                "END:STANDARD",
            }),
            "BEGIN:DAYLIGHT", "DTSTART:19700308T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
        ];
        var events = Enumerable.Range(0, 120).SelectMany(i => Event($"c{i}", "DTSTART;TZID=Evil:20261201T090000", null, $"Spread {i}", "RRULE:FREQ=WEEKLY",
            "EXDATE;TZID=Evil:" + string.Join(",", Enumerable.Range(0, 1000).Select(n => new DateTime(1001 + (i * 1000 + n) * 7 % 8000, 3, 1).ToString("yyyyMMdd'T'090000", CultureInfo.InvariantCulture)))));
        var ics = Ics(["BEGIN:VTIMEZONE", "TZID:Evil", .. observances, "END:VTIMEZONE", .. events]);

        var (result, work) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        Assert.InRange(work.Used, 1, IcalBudget.PerFeed / 2);
        Assert.InRange(result.Events.Count, 1, IcalCalendar.MaxOccurrences);
        // The rules still decide the offset inside the window: 09:00 in December is standard time, UTC-5.
        Assert.Contains(result.Events, e => e.Start == "2026-12-01T14:00:00Z");
    }

    [Fact]
    public void Rules_whose_filters_never_meet_stop_early_and_pay_for_their_work()
    {
        string[] weekdays = ["MO", "TU", "WE", "TH", "FR", "SA", "SU"];
        var byDay = string.Join(",", weekdays.Select(d => "1" + d).Concat(weekdays.Select(d => "2" + d)));
        var rule = $"RRULE:FREQ=YEARLY;BYMONTH=1,2,3,4,5,6,7,8,9,10,11,12;BYDAY={byDay};BYMONTHDAY={string.Join(",", Enumerable.Range(15, 17))}";
        var ics = Many(5_000, i => Event($"n{i}", "DTSTART:20200101T090000Z", null, $"Never {i}", rule));

        var (result, work) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        // Their empty periods are paid for: the feed runs out of budget instead of walking on.
        Assert.True(work.Spent);
        Assert.Empty(result.Events);
        Assert.True(result.Partial);

        // Alone, such a rule stops after its run of empty periods instead of walking all of them.
        Assert.Empty(Expand(Ics([.. Event("one", "DTSTART:20200101T090000Z", null, "Never", rule)]), Window("2026-12-01", "2026-12-31")));
    }
    [Theory]
    [InlineData("FREQ=DAILY;BYMONTH=2;BYMONTHDAY=29;COUNT=3")]
    [InlineData("FREQ=WEEKLY;BYMONTH=2;BYMONTHDAY=29;COUNT=3")]
    public void Leap_day_rules_find_days_years_apart(string rule)
    {
        var ics = Ics([.. Event("leap", "DTSTART:20010101T090000Z", null, "Leap day", "RRULE:" + rule)]);

        Assert.Equal(["2001-01-01T09:00:00Z", "2004-02-29T09:00:00Z", "2008-02-29T09:00:00Z"], Starts(ics, Window("2001-01-01", "2013-12-31")));
        Assert.Equal(
            ["2004-02-29T09:00:00Z", "2008-02-29T09:00:00Z", "2012-02-29T09:00:00Z"],
            Starts(Ics([.. Event("leap", "DTSTART:20040229T090000Z", null, "Leap day", "RRULE:" + rule)]), Window("2001-01-01", "2013-12-31")));
    }
    [Fact]
    public void Long_events_are_drawn_from_where_they_enter_the_window_and_keep_their_real_end()
    {
        var window = Window("2026-12-04", "2027-01-01");
        var season = new CalendarEvent("ical", "event", "ical-0-a", "Season", null, "2026-09-01", true, false, true, null, "2027-01-02");
        var late = new CalendarEvent("ical", "event", "ical-0-b", "Late show", null, "2026-12-18T23:00:00Z", false, false, true, null, "2026-12-19T01:00:00Z");
        var settings = new CalendarSettings();

        Assert.Equal((Day("2026-09-01"), Day("2027-01-01"), Day("2027-01-01")), Pick(CalendarCard.Days(season, settings, window)));
        var show = CalendarCard.Days(late, settings, window);
        Assert.Equal((Day("2026-12-18"), Day("2026-12-19"), Day("2026-12-19"), "11p", "1a"), (show.Date, show.LastDate, show.EndDate, show.Time, show.EndTime));

        // A long stretch inside the window is still capped, from its first visible day, with its real end kept.
        var year = new CalendarEvent("ical", "event", "ical-0-c", "Year", null, "2026-12-10", true, false, true, null, "2027-12-10");
        Assert.Equal((Day("2026-12-10"), Day("2026-12-10").AddDays(CalendarCard.MaxSpanDays), Day("2027-12-09")), Pick(CalendarCard.Days(year, settings, Window("2026-12-01", "2027-12-31"))));

        static (DateOnly, DateOnly, DateOnly) Pick((DateOnly Date, DateOnly LastDate, DateOnly EndDate, string? Time, string? EndTime) days) => (days.Date, days.LastDate, days.EndDate);
    }

    [Fact]
    public void An_rdate_repeating_an_instance_is_shown_once()
    {
        var ics = Ics(
            [.. Event("t", "DTSTART:20261201T090000Z", null, "Timed", "RRULE:FREQ=DAILY;COUNT=2", "RDATE:20261201T090000Z,20261202T090000Z,20261210T090000Z"),
             .. Event("d", "DTSTART;VALUE=DATE:20261203", null, "Dated", "RDATE;VALUE=DATE:20261203,20261211")]);

        Assert.Equal(
            ["2026-12-01T09:00:00Z", "2026-12-02T09:00:00Z", "2026-12-03", "2026-12-10T09:00:00Z", "2026-12-11"],
            Starts(ics, Window("2026-12-01", "2026-12-31")));
    }

    [Fact]
    public void Duration_days_are_nominal_across_a_clock_change()
    {
        var ics = Ics([.. Event("p", "DTSTART;TZID=America/New_York:20261031T090000", null, "Day long", "DURATION:P1DT1H")]);

        // 09:00 EDT on 31 October to 10:00 EST on 1 November: 26 hours, not 25.
        var e = Assert.Single(Expand(ics, Window("2026-10-01", "2026-11-30", NewYork)));
        Assert.Equal(("2026-10-31T13:00:00Z", "2026-11-01T15:00:00Z"), (e.Start, e.End));
    }

    [Fact]
    public void Every_exdate_counts_and_a_cut_short_feed_says_so()
    {
        var exdates = string.Join(",", Enumerable.Range(0, 1500).Select(i => new DateTime(2022, 1, 1).AddDays(i).ToString("yyyyMMdd'T'090000'Z'", CultureInfo.InvariantCulture)).Append("20261205T090000Z"));
        var ics = Ics([.. Event("x", "DTSTART:20261201T090000Z", null, "Daily", "RRULE:FREQ=DAILY;COUNT=7", "EXDATE:" + exdates)]);
        Assert.DoesNotContain("2026-12-05T09:00:00Z", Starts(ics, Window("2026-12-01", "2026-12-31")));

        // More VEVENTs than are read.
        var many = Many(IcalCalendar.MaxEvents + 1, i => Event($"m{i}", "DTSTART:20261201T090000Z", null, "Many"));
        Assert.True(Timed(many, Window("2026-12-01", "2026-12-31")).Result.Partial);

        // A COUNT rule whose instances in the window are out of reach shows its first instance and marks the feed partial.
        var far = Timed(Ics([.. Event("f", "DTSTART:19900101T090000Z", null, "Since 1990", "RRULE:FREQ=DAILY;COUNT=20000")]), Window("2026-12-01", "2026-12-31"));
        Assert.Empty(far.Result.Events);
        Assert.True(far.Result.Partial);
        Assert.False(Timed(Ics([.. Event("n", "DTSTART:20261101T090000Z", null, "Near", "RRULE:FREQ=DAILY;COUNT=100")]), Window("2026-12-01", "2026-12-31")).Result.Partial);
    }

    [Theory]
    [InlineData("19980105T090000Z", "FREQ=DAILY;COUNT=5")]
    [InlineData("19730101T090000Z", "FREQ=MONTHLY;BYDAY=1MO;COUNT=6")]
    [InlineData("19600101T090000Z", "FREQ=DAILY;COUNT=15000")]
    [InlineData("19700105T090000Z", "FREQ=WEEKLY;COUNT=2000")]
    public void Count_rules_that_ended_long_ago_are_not_a_partial_feed(string start, string rule)
    {
        var (result, _) = Timed(Ics([.. Event("old", "DTSTART:" + start, null, "History", "RRULE:" + rule)]), Window("2026-12-01", "2026-12-31"));

        Assert.Empty(result.Events);
        Assert.False(result.Partial);
    }
    [Fact]
    public void A_zone_rule_with_byday_and_bymonthday_changes_on_the_day_both_pick()
    {
        string[] zone =
        [
            "BEGIN:VTIMEZONE", "TZID:Second Sunday",
            "BEGIN:STANDARD", "DTSTART:19701101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=SU;BYMONTHDAY=1,2,3,4,5,6,7", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:19700308T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=SU;BYMONTHDAY=8,9,10,11,12,13,14", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
            "END:VTIMEZONE",
        ];
        // In 2026 the second Sunday of March is the 8th; the 1st (the first Sunday) is still standard time.
        var ics = Ics([.. zone, .. Event("a", "DTSTART;TZID=Second Sunday:20260302T090000"), .. Event("b", "DTSTART;TZID=Second Sunday:20260309T090000")]);

        Assert.Equal(["2026-03-02T14:00:00Z", "2026-03-09T13:00:00Z"], Starts(ics, Window("2026-03-01", "2026-03-31")));
    }
    private static readonly string[] CustomEastern =
    [
        "BEGIN:VTIMEZONE", "TZID:Custom Eastern",
        "BEGIN:STANDARD", "DTSTART:19701101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD",
        "BEGIN:DAYLIGHT", "DTSTART:19700308T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
        "END:VTIMEZONE",
    ];

    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Custom Eastern")]
    public void Times_the_clocks_skip_are_left_out_without_counting(string zone)
    {
        // Clocks go forward at 02:00 on 8 March 2026, so 02:30 that day doesn't exist.
        var ics = Ics([.. CustomEastern, .. Event("gap", $"DTSTART;TZID={zone}:20260306T023000", null, "Night shift", "RRULE:FREQ=DAILY;COUNT=4")]);

        Assert.Equal(["2026-03-06T07:30:00Z", "2026-03-07T07:30:00Z", "2026-03-09T06:30:00Z", "2026-03-10T06:30:00Z"], Starts(ics, Window("2026-03-01", "2026-03-31")));
    }

    [Fact]
    public void Offsets_no_clock_has_drop_that_part_of_the_zone_not_the_feed()
    {
        Assert.Equal(TimeSpan.FromHours(14), IcalZones.Offset("+1400"));
        Assert.Equal(TimeSpan.FromHours(-14), IcalZones.Offset("-1400"));
        Assert.Null(IcalZones.Offset("+1430"));
        Assert.Null(IcalZones.Offset("-1500"));

        var ics = Ics(
            ["BEGIN:VTIMEZONE", "TZID:Odd",
             "BEGIN:STANDARD", "DTSTART:19700101T000000", "TZOFFSETFROM:+1500", "TZOFFSETTO:+1500", "END:STANDARD",
             "BEGIN:DAYLIGHT", "DTSTART:19800101T000000", "TZOFFSETFROM:+0100", "TZOFFSETTO:+0200", "END:DAYLIGHT",
             "END:VTIMEZONE",
             .. Event("o", "DTSTART;TZID=Odd:20261201T090000"),
             .. Event("u", "DTSTART:20261202T090000Z")]);

        var (result, _) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        Assert.Equal(["2026-12-01T07:00:00Z", "2026-12-02T09:00:00Z"], result.Events.Select(e => e.Start).Order());
        Assert.True(result.Partial);
    }

    [Fact]
    public void Long_uids_keep_series_apart()
    {
        var prefix = new string('u', 300);
        var ics = Ics(
            [.. Event(prefix + "-one", "DTSTART:20261201T090000Z", null, "One", "RRULE:FREQ=DAILY;COUNT=2"),
             .. Event(prefix + "-two", "DTSTART:20261201T100000Z", null, "Two", "RRULE:FREQ=DAILY;COUNT=2"),
             .. Event(prefix + "-one", "DTSTART:20261202T090000Z", null, "One", "RECURRENCE-ID:20261202T090000Z", "STATUS:CANCELLED"),
             .. Event(new string('x', 2000), "DTSTART:20261203T090000Z", null, "Huge uid")]);

        Assert.Equal([("One", "2026-12-01T09:00:00Z"), ("Two", "2026-12-01T10:00:00Z"), ("Two", "2026-12-02T10:00:00Z"), ("Huge uid", "2026-12-03T09:00:00Z")],
            Expand(ics, Window("2026-12-01", "2026-12-31")).Select(e => (e.Title, e.Start)));
        Assert.StartsWith("sha256:", IcalCalendar.Read(ics)!.Events[^1].Uid, StringComparison.Ordinal);
    }

    [Fact]
    public void Floating_times_use_the_feeds_own_zone_named_by_x_wr_timezone()
    {
        var ics = Ics(["X-WR-TIMEZONE:Custom Eastern", .. CustomEastern, .. Event("f", "DTSTART:20261218T100000")]);

        Assert.Equal(["2026-12-18T15:00:00Z"], Starts(ics, Window("2026-12-01", "2026-12-31")));
    }

    [Fact]
    public void Mozilla_ids_with_three_part_names_find_their_zone()
    {
        Assert.Equal("2026-12-18T13:00:00Z",
            Assert.Single(Starts(Ics([.. Event("b", "DTSTART;TZID=/mozilla.org/20050126_1/America/Argentina/Buenos_Aires:20261218T100000")]), Window("2026-12-01", "2026-12-31"))));
    }

    [Fact]
    public void An_events_own_start_and_end_are_resolved_exactly_whatever_their_year()
    {
        // Started in EST and ended in EDT in 2015: every instance lasts six months less an hour.
        var ics = Ics([.. CustomEastern, .. Event("s", "DTSTART;TZID=Custom Eastern:20150110T090000", "DTEND;TZID=Custom Eastern:20150710T090000", "Season", "RRULE:FREQ=YEARLY")]);

        var e = Assert.Single(Expand(ics, Window("2026-01-01", "2026-01-31")));
        Assert.Equal(("2026-01-10T14:00:00Z", "2026-07-10T13:00:00Z"), (e.Start, e.End));
    }

    [Fact]
    public void Feed_zone_work_is_charged_to_the_budget()
    {
        string[] zone =
        [
            "BEGIN:VTIMEZONE", "TZID:Busy",
            .. Enumerable.Range(0, 100).SelectMany(i => new[]
            {
                "BEGIN:STANDARD", $"DTSTART:{1000 + i}1101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD",
            }),
            "END:VTIMEZONE",
        ];
        // Every event starts in a year of its own, and its start and end are resolved exactly.
        var ics = Ics([.. zone, .. Enumerable.Range(0, 3000).SelectMany(i =>
            Event($"y{i}", $"DTSTART;TZID=Busy:{1001 + i:0000}0601T090000", $"DTEND;TZID=Busy:{1001 + i:0000}0601T100000", "Yearly", "RRULE:FREQ=YEARLY"))]);

        var (result, work) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        // The zone's work is what runs the budget out: no event's own rule needs much.
        Assert.True(work.Spent);
        Assert.True(result.Partial);
    }

    [Fact]
    public void A_full_history_zone_with_local_mean_time_offsets_is_not_partial()
    {
        // Like Juneau's: local mean time +15:02:19 before 1867, then -08:57:41, then standard and daylight time.
        string[] juneau =
        [
            "BEGIN:VTIMEZONE", "TZID:Juneau History",
            "BEGIN:STANDARD", "DTSTART:18671018T000000", "TZOFFSETFROM:+150219", "TZOFFSETTO:-085741", "END:STANDARD",
            "BEGIN:STANDARD", "DTSTART:19001001T000000", "TZOFFSETFROM:-085741", "TZOFFSETTO:-0800", "END:STANDARD",
            "BEGIN:STANDARD", "DTSTART:19831106T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0800", "TZOFFSETTO:-0900", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:19840311T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "TZOFFSETFROM:-0900", "TZOFFSETTO:-0800", "END:DAYLIGHT",
            "END:VTIMEZONE",
        ];

        var (result, _) = Timed(Ics([.. juneau, .. Event("j", "DTSTART;TZID=Juneau History:20261201T090000")]), Window("2026-12-01", "2026-12-31"));

        Assert.Equal("2026-12-01T18:00:00Z", Assert.Single(result.Events).Start);
        Assert.False(result.Partial);
    }

    [Fact]
    public void Many_unknown_tzids_cost_little()
    {
        var junk = string.Join('/', Enumerable.Range(0, 48).Select(i => $"p{i}"));
        var ics = Many(5_000, i => Event($"t{i}", $"DTSTART;TZID=/{junk}/zone{i}:20261201T090000", null, "Unknown zone"));

        var (result, work) = Timed(ics, Window("2026-12-01", "2026-12-31"));

        // Each lookup is charged, so the budget ends them rather than letting them all run.
        Assert.True(work.Spent);
        Assert.True(result.Partial);
        Assert.NotEmpty(result.Events);
    }
    [Fact]
    public void A_moved_exception_keeps_the_id_of_the_instance_it_replaces()
    {
        var ics = Ics(
            [.. Event("series", "DTSTART;TZID=America/New_York:20261201T090000", null, "Daily", "RRULE:FREQ=DAILY;COUNT=3"),
             .. Event("series", "DTSTART;TZID=America/New_York:20261202T150000", null, "Daily, moved", "RECURRENCE-ID;TZID=America/New_York:20261202T090000"),
             .. Event("dates", "DTSTART;VALUE=DATE:20261205", null, "Dated", "RRULE:FREQ=DAILY;COUNT=2"),
             .. Event("dates", "DTSTART;VALUE=DATE:20261210", null, "Dated, moved", "RECURRENCE-ID;VALUE=DATE:20261206")]);

        var events = Expand(ics, Window("2026-12-01", "2026-12-31", NewYork));

        Assert.Equal(IdOf("series", "2026-12-02T14:00:00Z"), events.Single(e => e.Title == "Daily, moved").Id);
        Assert.Equal(IdOf("dates", "2026-12-06"), events.Single(e => e.Title == "Dated, moved").Id);
        Assert.Equal(events.Count, events.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void A_cancelled_exception_without_dtstart_still_cancels_its_instance()
    {
        var ics = Ics(
            [.. Event("series", "DTSTART:20261201T090000Z", null, "Daily", "RRULE:FREQ=DAILY;COUNT=3"),
             "BEGIN:VEVENT", "UID:series", "RECURRENCE-ID:20261202T090000Z", "STATUS:CANCELLED", "END:VEVENT"]);

        Assert.Equal(["2026-12-01T09:00:00Z", "2026-12-03T09:00:00Z"], Starts(ics, Window("2026-12-01", "2026-12-31")));
    }

    [Fact]
    public void A_utc_rdate_cant_bring_back_an_instance_taken_out_on_the_events_own_clock()
    {
        // 09:00 in New York is 14:00 UTC in December: each RDATE names an instance that was excluded, moved or cancelled.
        var ics = Ics(
            [.. Event("series", "DTSTART;TZID=America/New_York:20261201T090000", null, "Daily", "RRULE:FREQ=DAILY;COUNT=4",
                "EXDATE;TZID=America/New_York:20261202T090000", "RDATE:20261202T140000Z,20261203T140000Z,20261204T140000Z"),
             .. Event("series", "DTSTART;TZID=America/New_York:20261203T150000", null, "Daily, moved", "RECURRENCE-ID;TZID=America/New_York:20261203T090000"),
             "BEGIN:VEVENT", "UID:series", "RECURRENCE-ID;TZID=America/New_York:20261204T090000", "STATUS:CANCELLED", "END:VEVENT"]);

        Assert.Equal(["2026-12-01T14:00:00Z", "2026-12-03T20:00:00Z"], Starts(ics, Window("2026-12-01", "2026-12-31", NewYork)));
    }

    [Fact]
    public void Exception_and_extra_dates_at_the_calendars_edges_dont_drop_the_series()
    {
        // 0001-01-01 at +14:00 and 9999-12-31 at -14:00 are moments a DateTimeOffset can't hold: those dates are skipped,
        // the series and its changed instances stay.
        static string[] Zone(string id, string offset) =>
            ["BEGIN:VTIMEZONE", $"TZID:{id}", "BEGIN:STANDARD", "DTSTART:19700101T000000", $"TZOFFSETFROM:{offset}", $"TZOFFSETTO:{offset}", "END:STANDARD", "END:VTIMEZONE"];
        static string[] Series(string zone, string edge, int moved) =>
            [.. Event(zone, $"DTSTART;TZID={zone}:20261202T090000", null, zone, "RRULE:FREQ=DAILY;COUNT=2",
                $"EXDATE;TZID={zone}:{edge}", $"RDATE;TZID={zone}:{edge}"),
             .. Event(zone, $"DTSTART;TZID={zone}:202612{moved}T090000", null, zone + " moved", $"RECURRENCE-ID;TZID={zone}:{edge}")];
        var ics = Ics([.. Zone("Plus", "+1400"), .. Zone("Minus", "-1400"),
            .. Series("Plus", "00010101T000000", 10), .. Series("Minus", "99991231T230000", 11)]);

        var events = Expand(ics, Window("2026-12-01", "2026-12-31"));

        Assert.Equal(
            [("Plus", "2026-12-01T19:00:00Z"), ("Plus", "2026-12-02T19:00:00Z"), ("Minus", "2026-12-02T23:00:00Z"), ("Minus", "2026-12-03T23:00:00Z"),
             ("Plus moved", "2026-12-09T19:00:00Z"), ("Minus moved", "2026-12-11T23:00:00Z")],
            events.Select(e => (e.Title, e.Start)));
    }

    [Fact]
    public void An_exception_whose_moment_overflows_in_the_feeds_zone_only_loses_that_moment()
    {
        // A change from -14:00 to +14:00 skips 28 hours, so 9999-12-30 23:00 has no exact moment here: that EXDATE still
        // matches by wall clock, the other one by both, and the series stays. (Rules stop in 9998, so the series is RDATEs.)
        string[] zone =
        [
            "BEGIN:VTIMEZONE", "TZID:Edge",
            "BEGIN:STANDARD", "DTSTART:19700101T000000", "TZOFFSETFROM:-1400", "TZOFFSETTO:-1400", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:99991230T230000", "TZOFFSETFROM:-1400", "TZOFFSETTO:+1400", "END:DAYLIGHT",
            "END:VTIMEZONE",
        ];
        var ics = Ics([.. zone, .. Event("edge", "DTSTART;TZID=Edge:99991220T090000", null, "Daily",
            "RDATE;TZID=Edge:99991221T090000,99991222T090000,99991223T090000",
            "EXDATE;TZID=Edge:99991222T090000", "EXDATE;TZID=Edge:99991230T230000")]);

        Assert.Equal(["9999-12-20T23:00:00Z", "9999-12-21T23:00:00Z", "9999-12-23T23:00:00Z"],
            Starts(ics, Window("9999-12-20", "9999-12-28")));
    }

    [Theory]
    [InlineData("FREQ=DAILY;COUNT=abc")]
    [InlineData("FREQ=DAILY;COUNT=99999999999")]
    [InlineData("FREQ=DAILY;INTERVAL=two")]
    public void An_unreadable_count_or_interval_shows_the_first_instance_only(string rule)
    {
        Assert.False(IcalRule.Parse(rule).Supported);
        Assert.Equal(["2026-12-01T09:00:00Z"], Starts(Ics([.. Event("r", "DTSTART:20261201T090000Z", null, "Odd", "RRULE:" + rule)]), Window("2026-12-01", "2026-12-31")));
    }

    [Fact]
    public void Zone_parts_and_rdates_beyond_the_caps_mark_the_feed_partial()
    {
        static string[] Zone(int parts, int rdates) =>
        [
            "BEGIN:VTIMEZONE", "TZID:Capped",
            .. Enumerable.Range(0, parts).SelectMany(i => new[]
            {
                "BEGIN:STANDARD", $"DTSTART:{1900 + i}0101T000000", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0500",
                "RDATE:" + string.Join(",", Enumerable.Range(0, rdates).Select(d => new DateTime(1800, 1, 1).AddDays(d).ToString("yyyyMMdd'T'000000", CultureInfo.InvariantCulture))),
                "END:STANDARD",
            }),
            "END:VTIMEZONE",
        ];
        IcalExpansion Read(string[] zone) => Timed(Ics([.. zone, .. Event("c", "DTSTART;TZID=Capped:20261201T090000")]), Window("2026-12-01", "2026-12-31")).Result;

        Assert.False(Read(Zone(IcalZones.MaxObservances, IcalZones.MaxDatesPerObservance)).Partial);
        Assert.True(Read(Zone(IcalZones.MaxObservances + 1, 1)).Partial);
        Assert.True(Read(Zone(1, IcalZones.MaxDatesPerObservance + 1)).Partial);
    }

    [Fact]
    public void A_stretch_of_days_ending_at_midnight_has_no_until_time()
    {
        var settings = new CalendarSettings();
        var window = Window("2026-12-01", "2026-12-31");
        var days = new CalendarEvent("ical", "event", "ical-0-a", "Weekend", null, "2026-12-18T22:00:00Z", false, false, true, null, "2026-12-20T00:00:00Z");
        var evening = new CalendarEvent("ical", "event", "ical-0-b", "Late", null, "2026-12-18T22:00:00Z", false, false, true, null, "2026-12-19T00:00:00Z");

        var stretch = CalendarCard.Days(days, settings, window);
        Assert.Equal((Day("2026-12-19"), (string?)null), (stretch.EndDate, stretch.EndTime));
        var late = CalendarCard.Days(evening, settings, window);
        Assert.Equal((Day("2026-12-18"), "12a"), (late.EndDate, late.EndTime));
    }

    [Fact]
    public void Long_events_keep_their_real_end_and_overlap_the_window()
    {
        var ics = Ics(
            [.. Event("all", "DTSTART;VALUE=DATE:20250601", "DTEND;VALUE=DATE:20270601", "Two years"),
             .. Event("timed", "DTSTART:20250601T120000Z", "DTEND:20270601T120000Z", "Two years, timed")]);

        var events = Expand(ics, Window("2026-12-01", "2026-12-31"));

        Assert.Equal([("2025-06-01", "2027-06-01"), ("2025-06-01T12:00:00Z", "2027-06-01T12:00:00Z")], events.Select(e => (e.Start, e.End!)));
    }

    [Fact]
    public void Times_in_a_skipped_stretch_use_the_offset_from_before_it()
    {
        // Lord Howe Island's clocks go from 02:00 to 02:30 on 4 October 2026: 02:15 is read at +10:30.
        string[] lordHowe =
        [
            "BEGIN:VTIMEZONE", "TZID:Half Hour",
            "BEGIN:STANDARD", "DTSTART:19700405T020000", "RRULE:FREQ=YEARLY;BYMONTH=4;BYDAY=1SU", "TZOFFSETFROM:+1100", "TZOFFSETTO:+1030", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:19701004T020000", "RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=1SU", "TZOFFSETFROM:+1030", "TZOFFSETTO:+1100", "END:DAYLIGHT",
            "END:VTIMEZONE",
        ];
        var ics = Ics(
            [.. lordHowe,
             .. Event("system", "DTSTART;TZID=Australia/Lord_Howe:20261004T021500", null, "System"),
             .. Event("feed", "DTSTART;TZID=Half Hour:20261004T021500", null, "Feed"),
             .. Event("ny", "DTSTART;TZID=America/New_York:20260308T023000", null, "New York")]);

        var starts = Expand(ics, Window("2026-03-01", "2026-10-31")).ToDictionary(e => e.Title, e => e.Start);

        Assert.Equal("2026-10-03T15:45:00Z", starts["System"]);
        Assert.Equal("2026-10-03T15:45:00Z", starts["Feed"]);
        Assert.Equal("2026-03-08T07:30:00Z", starts["New York"]);
    }

    [Theory]
    [InlineData("COUNT=2", "2026-07-01T14:00:00Z")]
    [InlineData("INTERVAL=2", "2026-07-01T13:00:00Z")]
    [InlineData("UNTIL=20250401T000000Z", "2026-07-01T14:00:00Z")]
    public void Zone_rules_honour_count_interval_and_until(string limit, string expected)
    {
        // Daylight time from 2024 under the given limit: COUNT=2 and UNTIL end it after 2025, INTERVAL=2 skips 2025 only.
        string[] zone =
        [
            "BEGIN:VTIMEZONE", "TZID:Limited",
            "BEGIN:STANDARD", "DTSTART:19701101T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:20240310T020000", $"RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;{limit}", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
            "END:VTIMEZONE",
        ];

        Assert.Equal(expected, Assert.Single(Starts(Ics([.. zone, .. Event("l", "DTSTART;TZID=Limited:20260701T090000")]), Window("2026-07-01", "2026-07-31"))));
    }

    [Fact]
    public void Instances_and_ends_far_from_the_window_are_resolved_exactly()
    {
        // Started in June 2020 (daylight time, UTC-4) and still going in December 2026: its start is exact even though
        // 2020 is far outside the years worked out for the window. The 2021 instance is an EXDATE on the event's clock.
        var ics = Ics(
            [.. CustomEastern,
             .. Event("long", "DTSTART;TZID=Custom Eastern:20200601T090000", "DTEND;TZID=Custom Eastern:20270601T090000", "Seven years"),
             .. Event("nominal", "DTSTART;TZID=Custom Eastern:20200601T090000", null, "Nominal", "DURATION:P2400D", "RRULE:FREQ=YEARLY;COUNT=2",
                "EXDATE;TZID=Custom Eastern:20210601T090000", "RDATE;TZID=Custom Eastern:20200701T090000")]);

        var events = Expand(ics, Window("2026-12-01", "2026-12-31")).ToLookup(e => e.Title);

        Assert.Equal(("2020-06-01T13:00:00Z", "2027-06-01T13:00:00Z"), (events["Seven years"].Single().Start, events["Seven years"].Single().End));
        var end = new DateTime(2020, 6, 1).AddDays(2400);
        Assert.Equal(
            [("2020-06-01T13:00:00Z", $"{end:yyyy-MM-dd}T14:00:00Z"), ("2020-07-01T13:00:00Z", $"{new DateTime(2020, 7, 1).AddDays(2400):yyyy-MM-dd}T14:00:00Z")],
            events["Nominal"].Select(e => (e.Start, e.End!)));
    }

    [Fact]
    public void A_long_count_list_is_searched_not_scanned()
    {
        // A zone part with a huge COUNT lists ~10,000 changes; each yearly lookup must read a handful of them, not all.
        var changes = new CountingList(Enumerable.Range(0, 10_000).Select(i => new DateTime(1000 + (i / 2), 3, 1 + (i % 2))).ToList());

        Assert.Equal([new DateTime(2026, 3, 1), new DateTime(2026, 3, 2)], IcalZones.LatestTwo(changes, 2026));
        Assert.Equal([new DateTime(5999, 3, 1), new DateTime(5999, 3, 2)], IcalZones.LatestTwo(changes, 9000));
        Assert.Empty(IcalZones.LatestTwo(changes, 999));
        Assert.Equal([new DateTime(1000, 3, 1), new DateTime(1000, 3, 2)], IcalZones.LatestTwo(changes, 1000));
        Assert.InRange(changes.Reads, 1, 4 * (14 + 2));
    }

    /// <summary>A list that counts reads and refuses to be enumerated, so a linear scan fails the test.</summary>
    private sealed class CountingList(List<DateTime> items) : IReadOnlyList<DateTime>
    {
        public int Reads { get; private set; }

        public int Count => items.Count;

        public DateTime this[int index]
        {
            get
            {
                Reads++;
                return items[index];
            }
        }

        public IEnumerator<DateTime> GetEnumerator() => throw new InvalidOperationException("Scanned the whole list.");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void A_zone_rules_count_counts_the_changes_that_happen()
    {
        // A part that starts on 29 February with COUNT=2 changes in 2024 and 2028 (the years between have no such day),
        // and not in 2032.
        string[] zone =
        [
            "BEGIN:VTIMEZONE", "TZID:Leap",
            "BEGIN:STANDARD", "DTSTART:19700101T000000", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0500", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:20240229T000000", "RRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=29;COUNT=2", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
            "BEGIN:STANDARD", "DTSTART:20240301T000000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=1", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD",
            "END:VTIMEZONE",
        ];
        var ics = Ics([.. zone, .. Event("a", "DTSTART;TZID=Leap:20280229T120000", null, "2028"), .. Event("b", "DTSTART;TZID=Leap:20320229T120000", null, "2032")]);

        var starts = Expand(ics, Window("2028-02-01", "2032-02-29")).ToDictionary(e => e.Title, e => e.Start);

        Assert.Equal(("2028-02-29T16:00:00Z", "2032-02-29T17:00:00Z"), (starts["2028"], starts["2032"]));
    }
    [Fact]
    public void The_card_script_keeps_to_its_rendered_row_budget()
    {
        // 5,000 events lasting weeks would otherwise be hundreds of thousands of rows: the agenda lists an event once and
        // pages its rows, and a day in the month or week view stops at its own budget.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HomePort.slnx")))
        {
            root = root.Parent;
        }

        var script = File.ReadAllText(Path.Combine(root!.FullName, "src", "HomePort.Web", "wwwroot", "js", "widgets", "calendar.js"));

        Assert.Contains("const agendaPageRows = 150;", script, StringComparison.Ordinal);
        Assert.Contains("const dayRows = 40;", script, StringComparison.Ordinal);
        Assert.Contains("const listed = events.slice(0, state.agendaRows - shown);", script, StringComparison.Ordinal);
        Assert.Contains(".filter(event => (event.date < todayKey ? todayKey : event.date) === key)", script, StringComparison.Ordinal);
        Assert.Contains("state.agendaRows += agendaPageRows;", script, StringComparison.Ordinal);

        // The agenda shows each event's whole span; the month and week views what it is on each day.
        Assert.Contains("eventList(state, listed, key, true)", script, StringComparison.Ordinal);
        Assert.Contains("whole ? rangeLabel(event, dayKey) : when(event, dayKey)", script, StringComparison.Ordinal);
        // "Show more" is only offered when something is left (looking ahead past a full page) and hands focus to the first
        // new row, a programmatic focus target.
        Assert.Contains("more = agendaEvents(state, iso(date), todayKey).length > 0;", script, StringComparison.Ordinal);
        Assert.Contains("row.tabIndex = -1;", script, StringComparison.Ordinal);
        Assert.Contains("state.focusRow = state.agendaRows;", script, StringComparison.Ordinal);
        Assert.Contains("card.querySelector('[data-cal-focus]')?.focus();", script, StringComparison.Ordinal);
        Assert.Contains("eventList(state, events.slice(0, dayRows), dayKey)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("eventList(state, events, key)", script, StringComparison.Ordinal);
    }
    [Fact]
    public void An_ongoing_event_in_the_agenda_names_the_day_it_started()
    {
        // Listed under Today, a timed event that began on an earlier day reads "Fri 18 Dec 11p – Sun 20 Dec 1a".
        var script = CardScript();

        Assert.Contains("const rangeLabel = (event, dayKey) => {", script, StringComparison.Ordinal);
        Assert.Contains("const starts = event.date < dayKey ? `${day(event.date)} ${text(event.time)}` : text(event.time);", script, StringComparison.Ordinal);
        Assert.Contains("return `${starts} – ${day(endDate)}", script, StringComparison.Ordinal);
        Assert.Contains("rangeLabel(event, dayKey)", script, StringComparison.Ordinal);
    }

    private static string CardScript()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HomePort.slnx")))
        {
            root = root.Parent;
        }

        return File.ReadAllText(Path.Combine(root!.FullName, "src", "HomePort.Web", "wwwroot", "js", "widgets", "calendar.js"));
    }

    [Fact]
    public void Cancelling_stops_an_expansion_promptly()
    {
        var calendar = IcalCalendar.Read(Many(20_000, i => Event($"d{i}", "DTSTART:20260101T090000Z", null, "Daily", "RRULE:FREQ=DAILY")))!;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var budget = new IcalBudget(IcalBudget.PerFeed, cancelled.Token);

        Assert.ThrowsAny<OperationCanceledException>(() => calendar.Expand(0, Window("2026-12-01", "2026-12-31"), budget));
        // It noticed at its first look at the token, before doing more than one stretch of work.
        Assert.InRange(budget.Used, 0, IcalBudget.CheckEvery);
    }

    [Fact]
    public void The_card_says_which_feeds_were_cut_short()
    {
        CalendarSourceResult Source(string label, CalendarOutcome outcome, bool partial = false) => new(label, label, CalendarColors.Blue, outcome, [], partial);
        var window = Window("2026-12-01", "2026-12-31");

        Assert.Equal("Family is too big to show in full.",
            CalendarCard.Notes(new CalendarResult(window, new CalendarSettings(), [Source("Family", CalendarOutcome.Ok, partial: true)], [], 0)));
        Assert.Equal("Sonarr couldn't be read. 2 calendars are too big to show in full.",
            CalendarCard.Notes(new CalendarResult(window, new CalendarSettings(),
                [Source("Sonarr", CalendarOutcome.Unreachable), Source("A", CalendarOutcome.Ok, true), Source("B", CalendarOutcome.Ok, true)], [], 0)));
        Assert.Null(CalendarCard.Notes(new CalendarResult(window, new CalendarSettings(), [Source("Family", CalendarOutcome.Ok)], [], 0)));
    }
    private static double Contrast(string a, string b)
    {
        static double Luminance(string hex)
        {
            double Channel(int i)
            {
                var c = Convert.ToInt32(hex.Substring(1 + i * 2, 2), 16) / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return 0.2126 * Channel(0) + 0.7152 * Channel(1) + 0.0722 * Channel(2);
        }

        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
