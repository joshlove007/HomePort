using System.Globalization;
using Microsoft.AspNetCore.Components;

namespace HomePort.Web.Components.Portal;

/// <summary>Times on the account pages: "2 hours ago" in the text, the full time in a tooltip (made local by js/account.js).</summary>
internal static class AccountTime
{
    public static string Ago(DateTime then, DateTime now)
    {
        var age = now - then;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalMinutes < 60 ? Plural((int)age.TotalMinutes, "minute") + " ago"
            : age.TotalHours < 24 ? Plural((int)age.TotalHours, "hour") + " ago"
            : age.TotalDays < 2 ? "yesterday"
            : age.TotalDays < 30 ? Plural((int)age.TotalDays, "day") + " ago"
            : "on " + then.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
    }

    /// <summary>A <c>time</c> element that shows only the day, in the reader's own time zone, with the full time in the tooltip.</summary>
    public static RenderFragment Day(DateTime utc) => Write(utc, utc.ToString("d MMM yyyy", CultureInfo.InvariantCulture), "day");

    /// <summary>A <c>time</c> element; <paramref name="text"/> defaults to <see cref="Ago"/>.</summary>
    public static RenderFragment Element(DateTime utc, DateTime now, string? text = null) =>
        Write(utc, text ?? Ago(utc, now), text is null ? string.Empty : "text");

    private static RenderFragment Write(DateTime utc, string text, string local) => builder =>
    {
        builder.OpenElement(0, "time");
        builder.AddAttribute(1, "datetime", utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        builder.AddAttribute(2, "title", utc.ToString("d MMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture));
        builder.AddAttribute(3, "data-hp-local", local);
        builder.AddContent(4, text);
        builder.CloseElement();
    };

    private static string Plural(int count, string unit) =>
        count == 1 ? $"1 {unit}" : $"{count.ToString(CultureInfo.InvariantCulture)} {unit}s";
}
