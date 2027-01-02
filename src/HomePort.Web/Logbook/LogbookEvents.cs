using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomePort.Web.Logbook;

/// <summary>An event that passed strict parsing (docs/logbook-events.md §2.2 to §2.4 and §8).</summary>
internal sealed record LogbookEvent(
    string Id, string Source, string Type, string? Subject, DateTime Time, string Severity, bool Delivered, string? Critical)
{
    public const string HeartbeatType = "io.logbook.source.heartbeat.v1";
    public const string DroppedType = "io.logbook.events.dropped.v1";
    public const string WeakenedType = "io.logbook.security.weakened.v1";
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public bool IsHeartbeat => Type == HeartbeatType;

    /// <summary>A heartbeat's count of events waiting at the source.</summary>
    public int Queued { get; init; }
}

internal static partial class LogbookEvents
{
    /// <summary>Whether HomePort checks this type's data exactly (§2.4); others are kept as they are.</summary>
    public static bool IsKnown(string type) => type is LogbookEvent.HeartbeatType or LogbookEvent.DroppedType or LogbookEvent.WeakenedType;

    /// <summary>The event, when the body passes every rule for a sender of <paramref name="kind"/>; else null.</summary>
    public static LogbookEvent? Parse(ReadOnlyMemory<byte> body, string kind)
    {
        using var document = LogbookJson.Read(body);
        if (document is null ||
            LogbookJson.Members(document.RootElement, ["specversion", "id", "source", "type", "time", "datacontenttype", "severity", "data"],
                "subject", "delivered", "critical") is not { } members ||
            LogbookJson.Text(members["specversion"]) != "1.0" ||
            LogbookJson.Text(members["datacontenttype"]) != "application/json" ||
            LogbookJson.Text(members["id"]) is not { } id || !IdForm().IsMatch(id) ||
            LogbookJson.Text(members["source"]) is not { } source || !LogbookSources.IsSourceName(source) ||
            LogbookJson.Text(members["type"]) is not { } type || TypeForm().Match(type) is not { Success: true } typed ||
            (typed.Groups["namespace"].Value != kind && typed.Groups["namespace"].Value != "logbook") ||
            LogbookJson.Text(members["time"]) is not { Length: 24 } timeText ||
            !DateTime.TryParseExact(timeText, LogbookEvent.TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ||
            LogbookJson.Text(members["severity"]) is not ("info" or "warning" or "alert") ||
            members["data"].ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var severity = members["severity"].GetString()!;
        string? subject = null;
        if (members.TryGetValue("subject", out var subjectValue) &&
            (subject = LogbookJson.Text(subjectValue)) is not { } valid || (subject is not null && !SubjectForm().IsMatch(subject)))
        {
            return null;
        }

        var delivered = false;
        if (members.TryGetValue("delivered", out var deliveredValue))
        {
            if (LogbookJson.Text(deliveredValue) != "source")
            {
                return null;
            }

            delivered = true;
        }

        string? critical = null;
        if (members.TryGetValue("critical", out var criticalValue) &&
            ((critical = LogbookJson.Text(criticalValue)) is not ("integration" or "tier0") || severity != "alert"))
        {
            return null;
        }

        var parsed = new LogbookEvent(id, source, type, subject, time, severity, delivered, critical);
        return type switch
        {
            LogbookEvent.HeartbeatType => Heartbeat(parsed, members["data"]),
            LogbookEvent.DroppedType => Dropped(parsed, members["data"]),
            LogbookEvent.WeakenedType => Weakened(parsed, members["data"]),
            // A type HomePort doesn't know yet is kept as it is.
            _ => parsed,
        };
    }

    // The shared types (§8) are checked exactly: severity, subject, no critical, and data with just their members.
    private static LogbookEvent? Heartbeat(LogbookEvent parsed, JsonElement data) =>
        parsed is { Severity: "info", Subject: null, Critical: null } &&
        LogbookJson.Members(data, ["queued"]) is { } members && members["queued"].ValueKind == JsonValueKind.Number
            ? parsed with { Queued = members["queued"].GetInt32() }
            : null;

    private static LogbookEvent? Dropped(LogbookEvent parsed, JsonElement data)
    {
        if (parsed is not { Severity: "warning", Subject: null, Critical: null } ||
            LogbookJson.Members(data, ["dropped", "since"]) is not { } members ||
            LogbookJson.Members(members["dropped"], ["info", "warning", "alert"]) is not { } counts ||
            counts.Values.Any(count => count.ValueKind != JsonValueKind.Number) ||
            counts.Values.All(count => count.GetInt32() == 0) ||
            LogbookJson.Text(members["since"]) is not { Length: 24 } since ||
            !DateTime.TryParseExact(since, LogbookEvent.TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return null;
        }

        return parsed;
    }

    // Fixed words only, so there's nowhere for free text or an address. The subject is the setting, so each setting is
    // notified on its own. A name's characters are checked when it's shown (§2.5).
    private static LogbookEvent? Weakened(LogbookEvent parsed, JsonElement data) =>
        parsed is { Severity: "alert", Subject: { } subject, Critical: null } &&
        LogbookJson.Members(data, ["setting", "before", "after"], "by") is { } members &&
        IsWord(members["setting"]) && LogbookJson.Text(members["setting"]) == subject && IsWord(members["before"]) && IsWord(members["after"]) &&
        (!members.TryGetValue("by", out var by) || LogbookJson.Text(by) is { Length: > 0 } name && name.EnumerateRunes().Count() <= 64)
            ? parsed
            : null;

    private static bool IsWord(JsonElement value) => LogbookJson.Text(value) is { Length: <= 64 } word && WordForm().IsMatch(word);

    [GeneratedRegex("^[a-z]+(-[a-z]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex WordForm();

    [GeneratedRegex("^[0-9a-f]{32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdForm();

    [GeneratedRegex("^io\\.(?<namespace>[a-z]{1,16})\\.[a-z]{1,32}\\.[a-z]{1,32}\\.v[1-9][0-9]{0,8}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TypeForm();

    [GeneratedRegex("^[a-z0-9/._-]{1,256}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SubjectForm();
}
