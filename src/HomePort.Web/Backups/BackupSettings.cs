using System.Globalization;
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

    public TimeSpan? Interval => Schedule switch
    {
        Daily => TimeSpan.FromDays(1),
        Weekly => TimeSpan.FromDays(7),
        _ => null,
    };

    /// <summary>Why these settings can't be saved, or null.</summary>
    public string? Problem() =>
        Schedule is not (Off or Daily or Weekly) ? "Pick how often to back up."
        : KeepLast is < 0 or > MaxKeepLast ? $"Keep between 0 (all) and {MaxKeepLast} backups."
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

/// <summary>A backup as the admin page lists it: the file plus its note.</summary>
internal sealed record BackupRow(string Name, long Size, DateTime Created, BackupNote Note);

/// <summary>Lists the backups with their notes and keeps only the newest <see cref="BackupSettings.KeepLast"/>.</summary>
internal static class BackupCatalog
{
    public static List<BackupRow> List(HomePortDb db)
    {
        var folder = DatabaseBackups.Folder(db);
        return [.. DatabaseBackups.List(db).Select(file => new BackupRow(file.Name, file.Size, file.Created, BackupNote.Read(Path.Combine(folder, file.Name))))];
    }

    /// <summary>When a backup was made, from its name (<c>homeport-&lt;yyyyMMddHHmmss&gt;</c>, UTC, from the registered clock).</summary>
    public static DateTime? Stamp(string name) =>
        name.Length >= 23 && DateTime.TryParseExact(name.AsSpan(9, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    /// <summary>Deletes all but the newest <paramref name="keepLast"/> backups (0 keeps all) and returns their names.</summary>
    public static List<string> Prune(HomePortDb db, int keepLast)
    {
        if (keepLast <= 0)
        {
            return [];
        }

        var deleted = new List<string>();
        foreach (var old in DatabaseBackups.List(db).Skip(keepLast))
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
