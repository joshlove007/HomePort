using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Compat;

namespace HomePort.Web.Backups;

/// <summary>Settings section <c>backups</c>: scheduled backups and how many to keep.</summary>
internal sealed class BackupSettings
{
    public const string Section = "backups";
    public const string Off = "off";
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const int MaxKeepLast = 1000;

    /// <summary><see cref="Off"/>, <see cref="Daily"/> or <see cref="Weekly"/>.</summary>
    public string Schedule { get; set; } = Off;

    /// <summary>How many backups to keep, newest first; older ones are deleted after each new backup. 0 keeps them all.</summary>
    public int KeepLast { get; set; } = 14;

    /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    public TimeSpan? Interval => Schedule switch
    {
        Daily => TimeSpan.FromDays(1),
        Weekly => TimeSpan.FromDays(7),
        _ => null,
    };

    /// <summary>Whether there would be fewer backups than with <paramref name="before"/>, or they'd go back less far: seven daily ones cover a week, seven weekly ones seven.</summary>
    public bool KeepsLessThan(BackupSettings before) =>
        (Interval ?? TimeSpan.MaxValue) > (before.Interval ?? TimeSpan.MaxValue) || (KeepLast > 0 && (before.KeepLast == 0 || KeepLast < before.KeepLast)) ||
        (KeepLast > 0 && Interval is { } every && before.Interval is { } old && every * KeepLast < old * before.KeepLast);

    /// <summary>Why these settings can't be saved and in which field, or null.</summary>
    public (string Field, string Message)? Problem() =>
        Schedule is not (Off or Daily or Weekly) ? ("schedule", "Pick how often to back up: off, daily or weekly.")
        : KeepLast is < 0 or > MaxKeepLast ? ("keepLast", $"Keep between 0 (all) and {MaxKeepLast} backups.")
        : null;

    /// <summary>An unreadable section reads as the defaults.</summary>
    public static async Task<BackupSettings> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<BackupSettings>(Section, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return new BackupSettings();
        }
    }
}

/// <summary>
/// Settings section <c>backups.schedule</c>: when the last scheduled backup was made (UTC). Its own section, so saving
/// the page's settings never writes an older value back.
/// </summary>
internal sealed class BackupScheduleState
{
    public const string Section = "backups.schedule";

    public DateTime? LastRun { get; set; }

    public static async Task<BackupScheduleState> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<BackupScheduleState>(Section, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return new BackupScheduleState();
        }
    }
}

/// <summary>
/// The admin page's schedule-and-keep form: what's being edited and what was last saved. Refreshing the backup list
/// after an action never touches it, so unsaved edits survive a backup, a delete or a staged restore.
/// </summary>
internal sealed class BackupSettingsForm
{
    private readonly Components.Admin.FormSnapshot _saved = new();

    public BackupSettings Settings { get; private set; } = new();

    public bool IsDirty => _saved.IsDirty(Settings);

    /// <summary>The settings as stored, when the page opens.</summary>
    public void Load(BackupSettings stored)
    {
        Settings = stored;
        _saved.Take(stored);
    }

    /// <summary>A copy to save, so edits made while it's being saved can't slip into it.</summary>
    public BackupSettings Submit() => Components.Admin.FormSnapshot.Copy(Settings);

    /// <summary>After a successful save: the submitted copy is what's stored now; later edits stay unsaved.</summary>
    public void Saved(BackupSettings submitted) => _saved.Take(submitted);

    public void Discard() => Settings = _saved.Restore<BackupSettings>();
}

/// <summary>
/// A backup as the admin page lists it: the file plus its note. <see cref="KeptSafetyCopy"/> marks the newest copy taken
/// before a restore, which the retention never deletes (<see cref="BackupCatalog.Prune"/>).
/// </summary>
internal sealed record BackupRow(string Name, long Size, DateTime Created, BackupNote Note, bool KeptSafetyCopy = false);

/// <summary>Lists the backups with their notes and keeps only the newest <see cref="BackupSettings.KeepLast"/>.</summary>
internal static class BackupCatalog
{
    /// <summary>Newest first (<see cref="DatabaseBackups.List(HomePortDb)"/>), each with the time in its name: copying the data folder resets file times.</summary>
    public static List<BackupRow> List(HomePortDb db)
    {
        var folder = DatabaseBackups.Folder(db);
        var rows = DatabaseBackups.List(db).Select(file => new BackupRow(file.Name, file.Size, Stamp(file.Name) ?? file.Created, BackupNote.Read(Path.Combine(folder, file.Name)))).ToList();
        var safetyCopy = rows.FindIndex(row => row.Note.Kind == BackupNote.BeforeRestore);
        if (safetyCopy >= 0)
        {
            rows[safetyCopy] = rows[safetyCopy] with { KeptSafetyCopy = true };
        }

        return rows;
    }

    /// <summary>When a backup was made, from its name (<c>homeport-&lt;yyyyMMddHHmmss&gt;</c>, UTC, from the registered clock).</summary>
    public static DateTime? Stamp(string name) =>
        name.Length >= 23 && DateTime.TryParseExact(name.AsSpan(9, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    /// <summary>
    /// Whether a stored time lies in the future: the server's clock ran ahead when it was written. A few minutes are only
    /// the clock being set. Such a time says nothing about how old something is.
    /// </summary>
    public static bool IsAhead(DateTime time, DateTime now) => time > now + TimeSpan.FromMinutes(5);

    /// <summary>
    /// Deletes all but the newest <paramref name="keepLast"/> backups (0 keeps all) and returns their names. The newest
    /// safety copy from before a restore neither counts nor goes: it's the way back from the last restore, so it stays
    /// until a newer restore's copy takes its place (and then follows the retention) or an admin deletes it. Neither
    /// does a backup whose note can't be read, since it could be that copy, or one dated after <paramref name="now"/>
    /// (<see cref="IsAhead"/>), which would otherwise push out every new backup as an older one.
    /// </summary>
    public static List<string> Prune(HomePortDb db, int keepLast, DateTime now)
    {
        if (keepLast <= 0)
        {
            return [];
        }

        var deleted = new List<string>();
        foreach (var old in List(db).Where(row => !row.KeptSafetyCopy && row.Note.Kind != BackupNote.Unreadable && !IsAhead(row.Created, now)).Skip(keepLast))
        {
            try
            {
                if (DatabaseBackups.Delete(db, old.Name))
                {
                    deleted.Add(old.Name);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Tried again after the next backup.
            }
        }

        return deleted;
    }
}
