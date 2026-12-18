namespace HomePort.Web.Components.Admin;

/// <summary>The units a <see cref="DurationField"/> offers, by their length in milliseconds.</summary>
internal enum DurationUnit
{
    Seconds = 1000,
    Minutes = 60_000,
    Hours = 3_600_000,
}

/// <summary>
/// Settings keep durations in milliseconds (Organizr's names and values); forms show them in words. A stored value
/// is shown in the largest unit that holds it exactly (60000 is "1 minute", 1500 is "1.5 seconds"), so showing it and
/// saving it again never changes it.
/// </summary>
internal static class Durations
{
    private static readonly DurationUnit[] Largest = [DurationUnit.Hours, DurationUnit.Minutes, DurationUnit.Seconds];

    public static (decimal Amount, DurationUnit Unit) FromMilliseconds(int milliseconds)
    {
        foreach (var unit in Largest)
        {
            if (milliseconds != 0 && milliseconds % (int)unit == 0)
            {
                return (milliseconds / (int)unit, unit);
            }
        }

        return (milliseconds / 1000m, DurationUnit.Seconds);
    }

    /// <summary>Rounded to the nearest millisecond and kept within <see cref="int"/>.</summary>
    public static int ToMilliseconds(decimal amount, DurationUnit unit)
    {
        var milliseconds = Math.Round(amount * (int)unit, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(milliseconds, int.MinValue, int.MaxValue);
    }

    /// <summary>"seconds", or "second" for exactly one.</summary>
    public static string Name(DurationUnit unit, decimal amount)
    {
        var name = unit.ToString().ToLowerInvariant();
        return amount == 1 ? name[..^1] : name;
    }
}
