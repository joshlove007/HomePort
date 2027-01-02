using System.Text.Json;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// Where the watcher got to: the last audit entry it read and the Admin and Co-Admin accounts it last saw. Kept in
/// <c>&lt;DataPath&gt;/security-alerts.json</c>, not the database, so the watcher's bookkeeping never shows up as a
/// changed setting; a restart (after an import run while HomePort was stopped, say) neither repeats nor skips events.
/// </summary>
internal sealed class SecurityAlertState
{
    public const string FileName = "security-alerts.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public long AuditCursor { get; set; }

    /// <summary>Accounts in the Admin or Co-Admin group at the last look, with their group.</summary>
    public Dictionary<int, int> Admins { get; set; } = [];

    /// <summary>
    /// The names of <see cref="Admins"/>, so an alert about one deleted since (two-factor sign-in reset just before)
    /// still names them. Missing from files written before it; the database fills it in on the next look.
    /// </summary>
    public Dictionary<int, string> AdminNames { get; set; } = [];

    /// <summary>
    /// Entries after <see cref="AuditCursor"/> with a password or second-step reset that an alert about a new Admin named
    /// already: they aren't told again by themselves.
    /// </summary>
    public List<long> ToldResets { get; set; } = [];

    /// <summary>Whether the built-in gate was on at the last look (<c>gate.proxyEnabled</c>).</summary>
    public bool? GateOn { get; set; }

    /// <summary>
    /// The watched directory and app sign-on sections as last seen (their stored JSON, which never holds a secret), so
    /// a weakening saved while HomePort was stopped is still compared on the next start.
    /// </summary>
    public Dictionary<string, string> Tls { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Alerts queued or being delivered when this was saved; sent again after a restart. They hold no secrets.</summary>
    public List<SecurityAlert> Pending { get; set; } = [];

    /// <summary>Alerts that didn't fit in the queue, per event, not yet sent as a summary.</summary>
    public Dictionary<SecurityEvent, int> HeldBack { get; set; } = [];

    /// <summary>The windows still running, with their counters and the summaries still to come, and what decides who signs in since the last alert about it.</summary>
    public ThrottleState? Throttle { get; set; }

    /// <summary>The saved state, or null when there's none or it can't be read.</summary>
    public static SecurityAlertState? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<SecurityAlertState>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the state next to a temporary copy first, so a crash never leaves half a file.</summary>
    public void Save(string path)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
        File.Move(temporary, path, overwrite: true);
    }
}
