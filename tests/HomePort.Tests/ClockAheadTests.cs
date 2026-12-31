using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Plugins;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Users.Avatars;

namespace HomePort.Tests;

/// <summary>Whatever waits in memory for a time to pass doesn't wait for a clock that ran ahead and was put right.</summary>
public sealed class ClockAheadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 1, 0, TimeSpan.Zero);

    private static DateTime At => Now.UtcDateTime;

    [Theory]
    [InlineData(-61, true)]
    [InlineData(-59, false)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void An_interval_has_passed_when_it_did_or_when_the_last_time_is_ahead(int lastMinutes, bool passed)
    {
        Assert.Equal(passed, ClockAhead.HasPassed(TimeSpan.FromHours(1), At.AddMinutes(lastMinutes), At));
        Assert.Equal(passed, ClockAhead.HasPassed(TimeSpan.FromHours(1), Now.AddMinutes(lastMinutes), Now));
        Assert.True(ClockAhead.HasPassed(TimeSpan.FromHours(1), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void A_plugins_schedule_and_the_picture_refresh_plan_again()
    {
        var plan = new CronPlan();
        Assert.False(plan.IsDue(true, "*/5 * * * *", Now.AddDays(40), TimeZoneInfo.Utc));
        Assert.False(plan.IsDue(true, "*/5 * * * *", Now, TimeZoneInfo.Utc));
        Assert.True(plan.IsDue(true, "*/5 * * * *", Now.AddMinutes(4), TimeZoneInfo.Utc));

        // The clock is put right after a run too.
        plan.Completed(Now.AddDays(40), TimeZoneInfo.Utc);
        Assert.False(plan.IsDue(true, "*/5 * * * *", Now.AddMinutes(5), TimeZoneInfo.Utc));
        Assert.True(plan.IsDue(true, "*/5 * * * *", Now.AddMinutes(9), TimeZoneInfo.Utc));

        var pictures = new AvatarRefreshPlan();
        var settings = new AvatarSettings { CronEnabled = true, CronSchedule = "*/5 * * * *" };
        Assert.NotNull(pictures.Poll(settings, Now.AddDays(40), TimeZoneInfo.Utc));
        Assert.Equal(TimeSpan.FromMinutes(4), pictures.Poll(settings, Now, TimeZoneInfo.Utc));
        Assert.Null(pictures.Poll(settings, Now.AddMinutes(4), TimeZoneInfo.Utc));
    }

    [Fact]
    public void A_security_alert_isnt_held_by_a_window_from_the_future()
    {
        var throttle = new SecurityAlertThrottle();
        var ahead = At.AddDays(40);
        Assert.True(throttle.TryPass(Alert(ahead), ahead, out _));
        Assert.False(throttle.TryPass(Alert(ahead), ahead, out _));

        Assert.True(throttle.TryPass(Alert(At), At, out var extra));
        Assert.Equal(1, Assert.Single(extra).Count);

        // From here on it's an ordinary window, also for an entry noted while the clock was ahead and read afterwards.
        Assert.False(throttle.TryPass(Alert(ahead), At.AddMinutes(1), out _));
        Assert.Empty(throttle.Due(At.AddMinutes(9), At.AddMinutes(9)));
        Assert.Equal(1, Assert.Single(throttle.Due(At.AddMinutes(10), At.AddMinutes(10))).Count);
    }

    [Fact]
    public void The_limit_on_failed_sign_in_alerts_doesnt_last_until_a_future_time()
    {
        var throttle = new SecurityAlertThrottle();
        var ahead = At.AddDays(40);
        for (var i = 0; i < SecurityAlertThrottle.FailureCap; i++)
        {
            Assert.True(throttle.TryPass(Alert(ahead, "ahead" + i), ahead, out _));
        }

        Assert.False(throttle.TryPass(Alert(ahead, "over"), ahead, out _));

        Assert.True(throttle.TryPass(Alert(At, "now"), At, out _));
    }

    [Fact]
    public void What_was_held_while_the_clock_ran_ahead_is_summed_up_once_its_right()
    {
        var throttle = new SecurityAlertThrottle();
        var ahead = At.AddDays(40);
        throttle.TryPass(Alert(ahead), ahead, out _);
        throttle.TryPass(Alert(ahead), ahead, out _);

        Assert.Equal(1, Assert.Single(throttle.Due(At, At)).Count);
    }

    [Fact]
    public void While_catching_up_a_window_opened_by_the_clock_still_holds()
    {
        var throttle = new SecurityAlertThrottle();
        Assert.True(throttle.TryPass(Alert(At), At, out _));

        // The entries read so far are two hours old: behind the clock, not a clock that ran ahead.
        Assert.Empty(throttle.Due(At.AddHours(-2), At));
        Assert.False(throttle.TryPass(Alert(At.AddHours(-2)), At, out _));
    }

    [Fact]
    public void Failed_sign_ins_from_the_future_count_once_and_then_get_old()
    {
        var window = TimeSpan.FromMinutes(10);
        var counter = new FailedSignInCounter();
        counter.Add("a", At.AddDays(40), window);
        counter.Add("a", At.AddDays(40), window);

        Assert.Equal(3, counter.Add("a", At, window));
        Assert.Equal(1, counter.Add("a", At.AddMinutes(10), window));
    }

    private static SecurityAlert Alert(DateTime time, string who = "alex") =>
        new(SecurityEvent.FailedSignIns, "Failed sign-ins for " + who, "Text", time, "failed-signins:" + who) { Subjects = [who] };
}
