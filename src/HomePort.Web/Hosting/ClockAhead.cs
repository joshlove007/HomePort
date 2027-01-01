namespace HomePort.Web.Hosting;

/// <summary>
/// Times HomePort noted earlier (a last run, an alert's sending) that lie in the future: the server's clock ran ahead when
/// they were written and was then put right. They say nothing about how long ago something was, so whoever waits for a time
/// to pass leaves them out. Otherwise it would wait until the clock caught up, without a word.
/// </summary>
internal static class ClockAhead
{
    /// <summary>A few minutes ahead are only the clock being set.</summary>
    public static readonly TimeSpan Slack = HomePort.Data.AheadSessions.Slack;

    public static bool IsAhead(DateTime noted, DateTime now) => noted > now + Slack;

    public static bool IsAhead(DateTimeOffset noted, DateTimeOffset now) => noted - now > Slack;

    /// <summary>Whether <paramref name="interval"/> has passed since <paramref name="last"/>, or <paramref name="last"/> can't be right.</summary>
    public static bool HasPassed(TimeSpan interval, DateTime last, DateTime now) => now - last >= interval || IsAhead(last, now);

    public static bool HasPassed(TimeSpan interval, DateTimeOffset last, DateTimeOffset now) => now - last >= interval || IsAhead(last, now);
}
