using HomePort.Web.Users.Avatars;

namespace HomePort.Tests.Avatars;

public sealed class CronExpressionTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("30 3 * * *")]
    [InlineData("*/15 * * * *")]
    [InlineData("0 0-6/2 1,15 * MON-FRI")]
    [InlineData("5/10 * * jan-mar 7")]
    public void Valid_expressions_parse(string text) => Assert.True(CronExpression.TryParse(text, out _));

    [Theory]
    [InlineData("")]
    [InlineData("30 3 * *")]
    [InlineData("30 3 * * * *")]
    [InlineData("60 3 * * *")]
    [InlineData("30 24 * * *")]
    [InlineData("30 3 0 * *")]
    [InlineData("30 3 * 13 *")]
    [InlineData("30 3 * * 8")]
    [InlineData("*/0 * * * *")]
    [InlineData("5-1 * * * *")]
    [InlineData("1,,2 * * * *")]
    [InlineData("-1 * * * *")]
    [InlineData("a * * * *")]
    public void Invalid_expressions_are_refused(string text) => Assert.False(CronExpression.TryParse(text, out _));

    [Fact]
    public void The_default_runs_at_half_past_three_every_day()
    {
        Assert.True(CronExpression.TryParse(AvatarSettings.DefaultSchedule, out var cron));

        Assert.Equal(At(2026, 12, 18, 3, 30), cron.Next(At(2026, 12, 18, 1, 0), Utc));
        Assert.Equal(At(2026, 12, 19, 3, 30), cron.Next(At(2026, 12, 18, 3, 30), Utc));
        Assert.Equal(At(2027, 1, 1, 3, 30), cron.Next(At(2026, 12, 31, 4, 0), Utc));
    }

    [Fact]
    public void Steps_and_ranges_pick_the_next_matching_minute()
    {
        Assert.True(CronExpression.TryParse("*/15 9-17 * * *", out var cron));

        Assert.Equal(At(2026, 12, 18, 9, 15), cron.Next(At(2026, 12, 18, 9, 0), Utc));
        Assert.Equal(At(2026, 12, 18, 9, 0), cron.Next(At(2026, 12, 18, 3, 7), Utc));
        Assert.Equal(At(2026, 12, 19, 9, 0), cron.Next(At(2026, 12, 18, 17, 45), Utc));
    }

    [Fact]
    public void Either_day_field_matching_is_enough_when_both_are_restricted()
    {
        // Neither day field starts with *: the 1st of the month or any Monday. 2026-12-18 is a Friday, the 21st and 28th are Mondays.
        Assert.True(CronExpression.TryParse("0 12 1 * 1", out var cron));

        Assert.Equal(At(2026, 12, 21, 12, 0), cron.Next(At(2026, 12, 18, 0, 0), Utc));
        Assert.Equal(At(2027, 1, 1, 12, 0), cron.Next(At(2026, 12, 28, 13, 0), Utc));
    }

    [Fact]
    public void A_wildcard_step_in_one_day_field_still_restricts()
    {
        // Every other day of the month (1st, 3rd, ...), whatever the weekday; and only Mondays for */1 in the day field.
        Assert.True(CronExpression.TryParse("0 0 */2 * *", out var oddDays));
        Assert.True(CronExpression.TryParse("0 0 */1 * 1", out var mondays));

        Assert.Equal(At(2026, 12, 19, 0, 0), oddDays.Next(At(2026, 12, 18, 0, 0), Utc));
        Assert.Equal(At(2026, 12, 21, 0, 0), oddDays.Next(At(2026, 12, 19, 0, 0), Utc));
        Assert.Equal(At(2026, 12, 21, 0, 0), mondays.Next(At(2026, 12, 18, 0, 0), Utc));
    }

    [Theory]
    [InlineData("1/2147483647 * * * *")]
    [InlineData("0-59/2147483647 * * * *")]
    [InlineData("*/99999999999999999999 * * * *")]
    [InlineData("2147483647 * * * *")]
    [InlineData("1-2-3 * * * *")]
    [InlineData("*-5 * * * *")]
    [InlineData("/5 * * * *")]
    [InlineData("*/ * * * *")]
    [InlineData("1/-1 * * * *")]
    [InlineData("\u0661 * * * *")]
    [InlineData("0 0 * * MON-SUN")]
    public void Extreme_input_never_throws(string text)
    {
        if (CronExpression.TryParse(text, out var cron))
        {
            _ = cron.Next(At(2026, 12, 18, 0, 0), Utc);
        }
    }

    [Fact]
    public void Random_input_never_throws()
    {
        var random = new Random(20261218);
        const string alphabet = "0123456789*/-, \tJANMONSUNxyz";
        for (var i = 0; i < 2000; i++)
        {
            var text = new string([.. Enumerable.Range(0, random.Next(0, 40)).Select(_ => alphabet[random.Next(alphabet.Length)])]);
            if (CronExpression.TryParse(text, out var cron))
            {
                _ = cron.Next(At(2026, 12, 18, 0, 0), Utc);
            }
        }

        Assert.True(CronExpression.TryParse("1/2147483647 * * * *", out var huge));
        Assert.Equal(At(2026, 12, 18, 0, 1), huge.Next(At(2026, 12, 18, 0, 0), Utc));
    }

    [Fact]
    public void Sunday_is_both_zero_and_seven()
    {
        Assert.True(CronExpression.TryParse("0 8 * * 7", out var seven));
        Assert.True(CronExpression.TryParse("0 8 * * SUN", out var named));

        Assert.Equal(At(2026, 12, 20, 8, 0), seven.Next(At(2026, 12, 18, 0, 0), Utc));
        Assert.Equal(At(2026, 12, 20, 8, 0), named.Next(At(2026, 12, 18, 0, 0), Utc));
    }

    [Fact]
    public void An_impossible_date_gives_no_next_run()
    {
        Assert.True(CronExpression.TryParse("0 0 30 2 *", out var cron));

        Assert.Null(cron.Next(At(2026, 12, 18, 0, 0), Utc));
    }

    [Fact]
    public void Times_are_in_the_given_time_zone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+2", TimeSpan.FromHours(2), "Test+2", "Test+2");
        Assert.True(CronExpression.TryParse("30 3 * * *", out var cron));

        Assert.Equal(At(2026, 12, 19, 1, 30), cron.Next(At(2026, 12, 18, 2, 0), zone));
    }

    [Fact]
    public void A_time_skipped_by_daylight_saving_moves_to_the_next_day()
    {
        // Clocks jump from 02:00 to 03:00 on the last Sunday of March (2027-03-28).
        var zone = DaylightSavingZone();
        Assert.True(CronExpression.TryParse("30 2 * * *", out var cron));

        // 02:30 local doesn't exist on the 28th; the next run is 02:30 summer time (01:30 UTC) on the 29th.
        Assert.Equal(At(2027, 3, 29, 1, 30), cron.Next(At(2027, 3, 27, 3, 0), zone));
    }

    [Fact]
    public void A_time_repeated_by_daylight_saving_runs_once_in_each_pass()
    {
        // Clocks go back from 03:00 summer time to 02:00 on the last Sunday of October (2027-10-31): 02:00 to 03:00 local
        // happens twice, first at 01:00 to 02:00 UTC, then at 02:00 to 03:00 UTC.
        var zone = DaylightSavingZone();
        Assert.True(CronExpression.TryParse("30 2 * * *", out var daily));
        Assert.True(CronExpression.TryParse("*/15 * * * *", out var quarterly));

        Assert.Equal(At(2027, 10, 31, 1, 30), daily.Next(At(2027, 10, 30, 23, 0), zone));
        Assert.Equal(At(2027, 10, 31, 2, 30), daily.Next(At(2027, 10, 31, 1, 30), zone));
        Assert.Equal(At(2027, 11, 1, 2, 30), daily.Next(At(2027, 10, 31, 2, 30), zone));

        // No gap of an hour while the clock repeats: 02:45 summer time is followed by 02:00 standard time.
        Assert.Equal(At(2027, 10, 31, 2, 0), quarterly.Next(At(2027, 10, 31, 1, 45), zone));
        Assert.Equal(At(2027, 10, 31, 1, 0), quarterly.Next(At(2027, 10, 31, 0, 50), zone));
    }

    [Fact]
    public void Every_pass_of_a_two_hour_rollback_runs_once()
    {
        // Like Antarctica/Troll: +02 in summer, +00 in winter. On 2027-10-31 at 01:00 UTC the clock goes back from 03:00
        // to 01:00, so 01:00 to 03:00 local happens twice: at 23:00 to 01:00 UTC, then at 01:00 to 03:00 UTC.
        var zone = TwoHourZone();
        Assert.True(CronExpression.TryParse("30 1 * * *", out var early));
        Assert.True(CronExpression.TryParse("30 2 * * *", out var late));
        Assert.True(CronExpression.TryParse("15 1,2 * * *", out var both));

        Assert.Equal(At(2027, 10, 30, 23, 30), early.Next(At(2027, 10, 30, 22, 0), zone));
        Assert.Equal(At(2027, 10, 31, 1, 30), early.Next(At(2027, 10, 30, 23, 30), zone));
        Assert.Equal(At(2027, 11, 1, 1, 30), early.Next(At(2027, 10, 31, 1, 30), zone));

        Assert.Equal(At(2027, 10, 31, 0, 30), late.Next(At(2027, 10, 30, 23, 0), zone));
        Assert.Equal(At(2027, 10, 31, 2, 30), late.Next(At(2027, 10, 31, 0, 30), zone));
        Assert.Equal(At(2027, 11, 1, 2, 30), late.Next(At(2027, 10, 31, 2, 30), zone));

        var runs = new List<DateTimeOffset>();
        for (var time = At(2027, 10, 30, 22, 0); runs.Count < 5;)
        {
            time = both.Next(time, zone)!.Value;
            runs.Add(time);
        }

        Assert.Equal([At(2027, 10, 30, 23, 15), At(2027, 10, 31, 0, 15), At(2027, 10, 31, 1, 15), At(2027, 10, 31, 2, 15), At(2027, 11, 1, 1, 15)], runs);

        // In spring 01:00 to 03:00 local is skipped (2027-03-28 at 01:00 UTC): the next 02:30 is the day after.
        Assert.Equal(At(2027, 3, 29, 0, 30), late.Next(At(2027, 3, 27, 3, 0), zone));
    }

    private static TimeZoneInfo TwoHourZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(2),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 1, 0, 0, DateTimeKind.Unspecified), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0, DateTimeKind.Unspecified), 10, 5, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("Test Troll", TimeSpan.Zero, "Test Troll", "Test", "Test summer", [rule]);
    }

    private static TimeZoneInfo DaylightSavingZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0, DateTimeKind.Unspecified), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0, DateTimeKind.Unspecified), 10, 5, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("Test DST", TimeSpan.Zero, "Test DST", "Test", "Test summer", [rule]);
    }

    [Fact]
    public void A_refresh_that_comes_due_while_sleeping_still_runs_when_the_timer_wakes_late()
    {
        var plan = new AvatarRefreshPlan();
        var settings = new AvatarSettings { CronEnabled = true };

        Assert.Equal(AvatarRefreshService.CheckInterval, plan.Poll(settings, At(2026, 12, 18, 3, 20), Utc));
        Assert.Equal(TimeSpan.FromMinutes(5), plan.Poll(settings, At(2026, 12, 18, 3, 25), Utc));
        // The timer fires two seconds after 03:30: the 03:30 run still happens, once.
        Assert.Null(plan.Poll(settings, At(2026, 12, 18, 3, 30).AddSeconds(2), Utc));
        Assert.Equal(AvatarRefreshService.CheckInterval, plan.Poll(settings, At(2026, 12, 18, 3, 31), Utc));
    }

    [Fact]
    public void After_a_run_longer_than_the_interval_the_next_run_is_the_first_occurrence_after_it_ended()
    {
        var plan = new AvatarRefreshPlan();
        var settings = new AvatarSettings { CronEnabled = true, CronSchedule = "* * * * *" };
        var start = At(2026, 12, 18, 10, 0);

        Assert.Equal(TimeSpan.FromSeconds(30), plan.Poll(settings, start.AddSeconds(-30), Utc));
        Assert.Null(plan.Poll(settings, start.AddSeconds(1), Utc));
        // The run took 90 seconds: 10:01 passed meanwhile and isn't made up; the next run is 10:02.
        plan.Completed(start.AddSeconds(91), Utc);

        Assert.Equal(TimeSpan.FromSeconds(29), plan.Poll(settings, start.AddSeconds(91), Utc));
        Assert.Null(plan.Poll(settings, At(2026, 12, 18, 10, 2).AddSeconds(1), Utc));
    }

    [Fact]
    public void Turning_the_refresh_off_or_changing_the_schedule_forgets_the_pending_run()
    {
        var plan = new AvatarRefreshPlan();
        Assert.NotNull(plan.Poll(new AvatarSettings { CronEnabled = true }, At(2026, 12, 18, 3, 25), Utc));

        Assert.NotNull(plan.Poll(new AvatarSettings(), At(2026, 12, 18, 3, 30), Utc));
        Assert.NotNull(plan.Poll(new AvatarSettings { CronEnabled = true }, At(2026, 12, 18, 3, 31), Utc));
        Assert.NotNull(plan.Poll(new AvatarSettings { CronEnabled = true, CronSchedule = "0 4 * * *" }, At(2026, 12, 18, 3, 59), Utc));
        Assert.Null(plan.Poll(new AvatarSettings { CronEnabled = true, CronSchedule = "0 4 * * *" }, At(2026, 12, 18, 4, 0), Utc));
    }

    [Fact]
    public void The_refresh_has_no_next_run_while_it_or_sync_is_off_or_the_schedule_is_invalid()
    {
        var now = At(2026, 12, 18, 1, 0);

        Assert.Equal(At(2026, 12, 18, 3, 30), AvatarRefreshService.NextRun(new AvatarSettings { CronEnabled = true }, now, Utc));
        Assert.Null(AvatarRefreshService.NextRun(new AvatarSettings(), now, Utc));
        Assert.Null(AvatarRefreshService.NextRun(new AvatarSettings { CronEnabled = true, Sync = false }, now, Utc));
        Assert.Null(AvatarRefreshService.NextRun(new AvatarSettings { CronEnabled = true, CronSchedule = "nonsense" }, now, Utc));
    }
}
