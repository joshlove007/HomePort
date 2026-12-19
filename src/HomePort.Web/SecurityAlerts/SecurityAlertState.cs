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

    /// <summary>Whether the built-in gate was on at the last look (<c>gate.proxyEnabled</c>).</summary>
    public bool? GateOn { get; set; }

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
