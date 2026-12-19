using System.Globalization;

namespace HomePort.Web.Admin.Overview;

/// <summary>Times, lengths and sizes in plain words, for the admin Overview.</summary>
internal static class HumanText
{
    /// <summary>"just now", "5 minutes ago", "yesterday", "4 days ago", or the date once it's older than a week.</summary>
    public static string Ago(DateTime utc, DateTime now)
    {
        var age = now - utc;
        return age switch
        {
            { TotalMinutes: < 1 } => "just now",
            { TotalHours: < 1 } => Count((int)age.TotalMinutes, "minute") + " ago",
            { TotalDays: < 1 } => Count((int)age.TotalHours, "hour") + " ago",
            { TotalDays: < 2 } => "yesterday",
            { TotalDays: < 7 } => Count((int)age.TotalDays, "day") + " ago",
            _ => utc.ToString("d MMM yyyy", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>The two largest parts: "less than a minute", "45 minutes", "3 hours 10 minutes", "2 days 4 hours".</summary>
    public static string Length(TimeSpan length)
    {
        if (length < TimeSpan.FromMinutes(1))
        {
            return "less than a minute";
        }

        (int Value, string Unit)[] parts = [(length.Days, "day"), (length.Hours, "hour"), (length.Minutes, "minute")];
        return string.Join(" ", parts.SkipWhile(part => part.Value == 0).Take(2).Where(part => part.Value > 0).Select(part => Count(part.Value, part.Unit)));
    }

    /// <summary>"820 KB", "1.4 MB", "2.1 GB".</summary>
    public static string Size(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? Count((int)bytes, "byte") : value.ToString(value < 10 ? "0.#" : "0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string Count(int count, string unit) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + (count == 1 ? unit : unit + "s");
}
