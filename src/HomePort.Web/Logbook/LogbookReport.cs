using System.Globalization;
using System.Text.Json;
using HomePort.Data;

namespace HomePort.Web.Logbook;

/// <summary>
/// What an entry says, for the types HomePort knows (docs/logbook-events.md §8) and its own notes, so the Logbook page can
/// say it in a sentence. Null for everything else, which is shown as data.
/// </summary>
internal abstract record LogbookReport
{
    /// <summary>Events the source lost from then until it reported them, per severity.</summary>
    internal sealed record Lost(long Alerts, long Warnings, long Infos, DateTime Since) : LogbookReport;

    /// <summary>A security setting of the source protects less. <paramref name="By"/> is a name the source gave, as it came.</summary>
    internal sealed record Weakened(string Setting, string Before, string After, string? By) : LogbookReport;

    /// <summary>HomePort's note that a source stopped reporting.</summary>
    internal sealed record Silent(DateTime? LastHeard) : LogbookReport;

    /// <summary>HomePort's note that a silent source reports again.</summary>
    internal sealed record Heard : LogbookReport;

    /// <summary>HomePort's note that a source replaced its key.</summary>
    internal sealed record Rotated : LogbookReport;

    /// <summary>HomePort's note that a source ended its own connection.</summary>
    internal sealed record Disconnected : LogbookReport;

    public static LogbookReport? Of(LogbookEntry entry)
    {
        if (entry.KeyId.Length == 0)
        {
            return entry.Type switch
            {
                LogbookSilence.SilentType => new Silent(ReadLastHeard(entry.Body)),
                LogbookSilence.HeardType => new Heard(),
                LogbookRotation.RotatedType => new Rotated(),
                LogbookSources.DisconnectedType => new Disconnected(),
                _ => null,
            };
        }

        // Checked again: an entry from before HomePort knew its type may hold anything.
        if (entry.Type is not (LogbookEvent.DroppedType or LogbookEvent.WeakenedType) ||
            LogbookEvents.Parse(entry.Body, LogbookNotifier.KindOf(entry.Source)) is not { } parsed || parsed.Type != entry.Type)
        {
            return null;
        }

        using var document = JsonDocument.Parse(entry.Body);
        var data = document.RootElement.GetProperty("data");
        if (entry.Type == LogbookEvent.WeakenedType)
        {
            return new Weakened(data.GetProperty("setting").GetString()!, data.GetProperty("before").GetString()!, data.GetProperty("after").GetString()!,
                data.TryGetProperty("by", out var by) ? by.GetString() : null);
        }

        var dropped = data.GetProperty("dropped");
        return new Lost(dropped.GetProperty("alert").GetInt64(), dropped.GetProperty("warning").GetInt64(), dropped.GetProperty("info").GetInt64(),
            Time(data.GetProperty("since").GetString())!.Value);
    }

    /// <summary>What was lost, for example "12 events: 2 alerts, 3 warnings and 7 info events", or "1 alert" when it's all one sort.</summary>
    public static string LostWords(Lost lost)
    {
        string[] parts = [.. new[] { Count(lost.Alerts, "alert"), Count(lost.Warnings, "warning"), Count(lost.Infos, "info event") }.OfType<string>()];
        return parts.Length == 1
            ? parts[0]
            : $"{Count(lost.Alerts + lost.Warnings + lost.Infos, "event")} ({string.Join(", ", parts[..^1])} and {parts[^1]})";
    }

    /// <summary>
    /// A fixed word such as <c>trusted-proxies</c>, as people write it. Checked for a secret as it came: with spaces,
    /// <c>bearer-authentication</c> would look like a bearer token.
    /// </summary>
    public static string Word(string word) => Components.Admin.LogbookPage.Shown(word) is var shown && shown == word ? word.Replace('-', ' ') : shown;

    private static string? Count(long count, string one) => count == 0 ? null
        : count.ToString("N0", CultureInfo.InvariantCulture) + " " + one + (count == 1 ? string.Empty : "s");

    private static DateTime? ReadLastHeard(byte[] body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("data").TryGetProperty("lastHeard", out var heard) && heard.ValueKind == JsonValueKind.String ? Time(heard.GetString()) : null;
    }

    private static DateTime? Time(string? text) => DateTime.TryParseExact(text, LogbookEvent.TimeFormat, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : null;
}
